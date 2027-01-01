using System.Net;
using SMBLibrary;
using SMBLibrary.Client;
using FileAttributes = SMBLibrary.FileAttributes;

namespace MatFile.Tests.Fixtures;

/// <summary>
/// Eine SMB-Freigabe im Speicher, mit den Antworten eines Windows-Servers: Groß- und Kleinschreibung zählt nicht, eine Junction wird auf dem
/// Server aufgelöst, und was ein anderes Programm offen hat (<see cref="InUse"/>) oder dem Konto verschlossen ist (<see cref="Closed"/>), lässt sich
/// nur ansehen. Mit <see cref="Answer"/> antwortet sie auf einen Aufruf, was echte Server nur an schlechten Tagen sagen.
/// </summary>
internal sealed class FakeSmbServer : ISMBClient, ISMBFileStore
{
    /// <param name="Tag">Die Art eines Eintrags mit ReparsePoint.</param>
    public sealed record Entry(FileAttributes Attributes, byte[] Content, string? LeadsTo = null, uint Tag = 0);

    public sealed record Opened(string Path, AccessMask Access, ShareAccess Share, CreateDisposition Disposition, CreateOptions Options);

    /// <summary>Alles, was es gibt, nach vollem Pfad mit Backslashes. Die Wurzel gibt es immer.</summary>
    public Dictionary<string, Entry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> InUse { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Closed { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Shares { get; } = ["Daten"];

    /// <summary>Aufruf und Pfad; null überlässt die Antwort dem Server.</summary>
    public Func<string, string, NTStatus?> Answer { get; set; } = (_, _) => null;

    /// <summary>Alle Aufrufe der Reihe nach.</summary>
    public List<string> Calls { get; } = [];

    public List<Opened> Opens { get; } = [];

    public List<(string From, string To, bool Replace)> Renames { get; } = [];

    /// <summary>So viel überträgt ein Aufruf höchstens.</summary>
    public uint Block { get; set; } = 64 * 1024;

    public FakeSmbServer File(string path, string content = "", FileAttributes attributes = FileAttributes.Archive)
    {
        Entries[path] = new(attributes, System.Text.Encoding.UTF8.GetBytes(content));
        return this;
    }

    public FakeSmbServer Folder(string path)
    {
        Entries[path] = new(FileAttributes.Directory, []);
        return this;
    }

    /// <summary>Ein richtiger Ordner, der auch das Kennzeichen trägt, wie einer von OneDrive.</summary>
    public FakeSmbServer CloudFolder(string path)
    {
        Entries[path] = new(FileAttributes.Directory | FileAttributes.ReparsePoint, [], Tag: 0x9000001A);
        return this;
    }

    public FakeSmbServer Junction(string path, string target)
    {
        Entries[path] = new(FileAttributes.Directory | FileAttributes.ReparsePoint, [], target, 0xA0000003);
        return this;
    }

    /// <summary>Ein Link, der selbst wie eine Datei aussieht: das Kennzeichen setzt nicht jeder Server.</summary>
    public FakeSmbServer PlainLink(string path, string target)
    {
        Entries[path] = new(FileAttributes.Normal, [], target);
        return this;
    }

    /// <summary>Ein Link auf der Platte eines Samba-Servers: er folgt ihm stillschweigend, und es sieht aus wie ein Ordner.</summary>
    public FakeSmbServer HiddenLink(string path, string target)
    {
        Entries[path] = new(FileAttributes.Directory, [], target);
        return this;
    }

    /// <summary>Gibt der Server Ordnern Nummern, wie Samba die Inodes? Sonst sagt er 0.</summary>
    public bool HasIds { get; set; } = true;

    public string? ContentOf(string path) => Entries.TryGetValue(path, out var entry) ? System.Text.Encoding.UTF8.GetString(entry.Content) : null;

    // ---------------------------------------------------------------- Verbindung

    uint ISMBClient.MaxReadSize => Block;
    uint ISMBClient.MaxWriteSize => Block;
    uint ISMBFileStore.MaxReadSize => Block;
    uint ISMBFileStore.MaxWriteSize => Block;
    bool ISMBClient.IsConnected => true;

    ISMBFileStore? ISMBClient.TreeConnect(string shareName, out NTStatus status)
    {
        status = Ask("TreeConnect", shareName) ?? NTStatus.STATUS_SUCCESS;
        return status == NTStatus.STATUS_SUCCESS ? this : null;
    }

    List<string>? ISMBClient.ListShares(out NTStatus status)
    {
        status = Ask("ListShares", "") ?? NTStatus.STATUS_SUCCESS;
        return status == NTStatus.STATUS_SUCCESS ? [.. Shares] : null;
    }

    NTStatus ISMBClient.Logoff() => Ask("Logoff", "") ?? NTStatus.STATUS_SUCCESS;
    void ISMBClient.Disconnect() => Calls.Add("Disconnect");
    NTStatus ISMBFileStore.Disconnect() => Ask("TreeDisconnect", "") ?? NTStatus.STATUS_SUCCESS;

    // ---------------------------------------------------------------- Dateien

    public NTStatus CreateFile(
        out object? handle, out FileStatus fileStatus, string path, AccessMask desiredAccess, FileAttributes fileAttributes,
        ShareAccess shareAccess, CreateDisposition createDisposition, CreateOptions createOptions, SecurityContext? securityContext)
    {
        handle = null;
        fileStatus = FileStatus.FILE_DOES_NOT_EXIST;
        Opens.Add(new(path, desiredAccess, shareAccess, createDisposition, createOptions));

        if (Ask("Open", path) is { } status)
        {
            return status;
        }

        var real = Follow(path, createOptions.HasFlag(CreateOptions.FILE_OPEN_REPARSE_POINT));

        if (real.Contains('\\') && !Entries.ContainsKey(ParentOf(real)))
        {
            return NTStatus.STATUS_OBJECT_PATH_NOT_FOUND;
        }

        var entry = real.Length == 0 ? new Entry(FileAttributes.Directory, []) : Entries.GetValueOrDefault(real);

        if (entry is null)
        {
            if (createDisposition == CreateDisposition.FILE_OPEN)
            {
                return NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
            }

            Entries[real] = new(createOptions.HasFlag(CreateOptions.FILE_DIRECTORY_FILE) ? FileAttributes.Directory : FileAttributes.Archive, []);
        }
        else if (entry.Attributes.HasFlag(FileAttributes.Directory) && createOptions.HasFlag(CreateOptions.FILE_NON_DIRECTORY_FILE))
        {
            return NTStatus.STATUS_FILE_IS_A_DIRECTORY;
        }
        else if (createDisposition == CreateDisposition.FILE_CREATE)
        {
            return NTStatus.STATUS_OBJECT_NAME_COLLISION;
        }
        else if (!entry.Attributes.HasFlag(FileAttributes.Directory) && createOptions.HasFlag(CreateOptions.FILE_DIRECTORY_FILE))
        {
            return NTStatus.STATUS_NOT_A_DIRECTORY;
        }
        else if ((InUse.Contains(real) || Closed.Contains(real))
                 && (desiredAccess & ~AccessMask.SYNCHRONIZE) != (AccessMask)FileAccessMask.FILE_READ_ATTRIBUTES)
        {
            return InUse.Contains(real) ? NTStatus.STATUS_SHARING_VIOLATION : NTStatus.STATUS_ACCESS_DENIED;
        }
        else if (createDisposition == CreateDisposition.FILE_OVERWRITE_IF)
        {
            Entries[real] = entry with { Content = [] };
        }

        handle = real;
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus CloseFile(object handle) => Ask("Close", (string)handle) ?? NTStatus.STATUS_SUCCESS;

    public NTStatus ReadFile(out byte[]? data, object handle, long offset, int maxCount)
    {
        data = null;

        if (Ask("Read", (string)handle) is { } status)
        {
            data = status == NTStatus.STATUS_SUCCESS ? [] : null;
            return status;
        }

        var content = Entries[(string)handle].Content;

        if (offset >= content.Length)
        {
            return NTStatus.STATUS_END_OF_FILE;
        }

        data = content.AsSpan((int)offset, (int)Math.Min(maxCount, content.Length - offset)).ToArray();
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
    {
        numberOfBytesWritten = 0;

        if (Ask("Write", (string)handle) is { } status)
        {
            return status;
        }

        var entry = Entries[(string)handle];
        Entries[(string)handle] = entry with { Content = [.. entry.Content.AsSpan(0, (int)offset), .. data] };
        numberOfBytesWritten = data.Length;
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus QueryDirectory(
        out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass)
    {
        result = [];

        if (Ask("List", (string)handle) is { } status)
        {
            return status;
        }

        result.Add(new FileIdBothDirectoryInformation { FileName = ".", FileAttributes = FileAttributes.Directory, FileId = IdOf((string)handle) });
        result.Add(new FileIdBothDirectoryInformation { FileName = "..", FileAttributes = FileAttributes.Directory, FileId = IdOf(ParentOf((string)handle)) });
        result.AddRange(ChildrenOf((string)handle).Select(path => new FileIdBothDirectoryInformation
        {
            FileName = path[(path.LastIndexOf('\\') + 1)..],
            FileAttributes = Entries[path].Attributes,
            FileId = IdOf(Follow(path, itself: false)),
            // Ohne Kennzeichen steht hier die Länge der erweiterten Attribute, und die darf beliebig aussehen.
            EaSize = Entries[path].Attributes.HasFlag(FileAttributes.ReparsePoint) ? Entries[path].Tag : uint.MaxValue,
            EndOfFile = Entries[path].Content.Length,
            LastWriteTime = DateTime.UnixEpoch
        }));

        return NTStatus.STATUS_NO_MORE_FILES;
    }

    public NTStatus GetFileInformation(out FileInformation? result, object handle, FileInformationClass informationClass)
    {
        result = null;

        if (Ask("Describe", (string)handle) is { } status)
        {
            return status;
        }

        var entry = Entries.GetValueOrDefault((string)handle) ?? new Entry(FileAttributes.Directory, []);

        result = informationClass switch
        {
            FileInformationClass.FileBasicInformation => new FileBasicInformation { FileAttributes = entry.Attributes, LastWriteTime = new SetFileTime(DateTime.UnixEpoch) },
            FileInformationClass.FileAttributeTagInformation => new FileAttributeTagInformation { FileAttributes = entry.Attributes, ReparsePointTag = entry.Tag },
            _ => new FileStandardInformation { EndOfFile = entry.Content.Length }
        };

        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus SetFileInformation(object handle, FileInformation information)
    {
        var path = (string)handle;

        if (information is FileRenameInformationType2 rename)
        {
            Renames.Add((path, rename.FileName, rename.ReplaceIfExists));
            return Ask("Rename", path) ?? Rename(path, rename.FileName, rename.ReplaceIfExists);
        }

        if (Ask("Delete", path) is { } status)
        {
            return status;
        }

        if (ChildrenOf(path).Any()
            || (Entries[path] is { LeadsTo: { } target } link && !link.Attributes.HasFlag(FileAttributes.ReparsePoint) && ChildrenOf(target).Any()))
        {
            return NTStatus.STATUS_DIRECTORY_NOT_EMPTY;
        }

        Entries.Remove(path);
        return NTStatus.STATUS_SUCCESS;
    }

    public NTStatus GetFileSystemInformation(out FileSystemInformation? result, FileSystemInformationClass informationClass)
    {
        result = null;

        if (Ask("Space", "") is { } status)
        {
            return status;
        }

        result = new FileFsFullSizeInformation { TotalAllocationUnits = 100, CallerAvailableAllocationUnits = 40, SectorsPerAllocationUnit = 8, BytesPerSector = 512 };
        return NTStatus.STATUS_SUCCESS;
    }

    private NTStatus Rename(string from, string to, bool replace)
    {
        if (!string.Equals(from, to, StringComparison.OrdinalIgnoreCase) && Entries.TryGetValue(to, out var there))
        {
            if (!replace || there.Attributes.HasFlag(FileAttributes.Directory))
            {
                return replace ? NTStatus.STATUS_ACCESS_DENIED : NTStatus.STATUS_OBJECT_NAME_COLLISION;
            }
        }

        foreach (var path in Entries.Keys.Where(path => path.StartsWith(from + '\\', StringComparison.OrdinalIgnoreCase)).Append(from).ToList())
        {
            Entries.Remove(path, out var entry);
            Entries.Remove(to + path[from.Length..]);
            Entries[to + path[from.Length..]] = entry!;
        }

        return NTStatus.STATUS_SUCCESS;
    }

    /// <summary>Den Weg über Junctions geht der Server, der Client sieht davon nichts - außer er will die letzte selbst.</summary>
    private string Follow(string path, bool itself)
    {
        foreach (var (link, entry) in Entries.Where(pair => pair.Value.LeadsTo is not null))
        {
            if (path.StartsWith(link + '\\', StringComparison.OrdinalIgnoreCase) || (!itself && path.Equals(link, StringComparison.OrdinalIgnoreCase)))
            {
                return entry.LeadsTo + path[link.Length..];
            }
        }

        return path;
    }

    private ulong IdOf(string path) => HasIds ? path.ToUpperInvariant().Aggregate(7UL, (id, letter) => (id * 31) + letter) : 0;

    private IEnumerable<string> ChildrenOf(string folder) => Entries.Keys.Where(path => ParentOf(path).Equals(folder, StringComparison.OrdinalIgnoreCase)).Order();

    private static string ParentOf(string path) => path.LastIndexOf('\\') is > 0 and var cut ? path[..cut] : string.Empty;

    private NTStatus? Ask(string call, string path)
    {
        Calls.Add(call);
        return Answer(call, path);
    }

    // ---------------------------------------------------------------- Braucht MatFile nicht

    bool ISMBClient.Connect(string serverName, SMBTransportType transport) => throw new NotSupportedException();
    bool ISMBClient.Connect(IPAddress serverAddress, SMBTransportType transport) => throw new NotSupportedException();
    NTStatus ISMBClient.Login(string domainName, string userName, string password) => throw new NotSupportedException();
    NTStatus ISMBClient.Login(string domainName, string userName, string password, AuthenticationMethod authenticationMethod) => throw new NotSupportedException();
    NTStatus ISMBClient.Echo() => throw new NotSupportedException();
    public NTStatus FlushFileBuffers(object handle) => throw new NotSupportedException();
    public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => throw new NotSupportedException();
    public NTStatus UnlockFile(object handle, long byteOffset, long length) => throw new NotSupportedException();
    public NTStatus SetFileSystemInformation(FileSystemInformation information) => throw new NotSupportedException();
    public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation) => throw new NotSupportedException();
    public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => throw new NotSupportedException();
    public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize, OnNotifyChangeCompleted onNotifyChangeCompleted, object context) => throw new NotSupportedException();
    public NTStatus Cancel(object ioRequest) => throw new NotSupportedException();
    public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength) => throw new NotSupportedException();
}
