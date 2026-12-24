namespace MatFile.Web.Storage;

/// <summary>
/// Zentrale Pfadprüfung: jeder Pfad wird kanonisiert und muss innerhalb seines Roots liegen.
/// Ohne Ausnahme für alle Provider - hier entscheidet sich, ob ein Ausbruch möglich ist.
/// </summary>
public static class PathGuard
{
    private static readonly StringComparison Comparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>So vielen Links folgt auch Linux höchstens.</summary>
    private const int MaxLinks = 40;

    /// <summary>
    /// Bringt einen relativen Pfad in die interne Form: Schrägstriche, ohne führende/abschließende Trenner.
    /// Leerzeichen bleiben stehen: "a.txt" und "a.txt " sind zwei Dateien. Wer einen getippten Namen annimmt, kürzt ihn selbst.
    /// </summary>
    public static string Normalize(string? relativePath)
        => string.IsNullOrWhiteSpace(relativePath) ? string.Empty : WithoutOuterSlashes(relativePath);

    private static string WithoutOuterSlashes(string value) => value.Replace('\\', '/').Trim('/');

    /// <summary>Elternpfad in interner Form, oder null auf oberster Ebene.</summary>
    public static string? GetParent(string? relativePath)
    {
        var normalized = Normalize(relativePath);
        if (normalized.Length == 0)
        {
            return null;
        }

        var index = normalized.LastIndexOf('/');
        return index < 0 ? string.Empty : normalized[..index];
    }

    public static string Combine(string? relativePath, string name)
    {
        // Der Name auch dann, wenn er nur aus Leerzeichen besteht - ohne ihn stünde hier der Ordner selbst.
        var normalized = Normalize(relativePath);
        return normalized.Length == 0 ? WithoutOuterSlashes(name) : $"{normalized}/{WithoutOuterSlashes(name)}";
    }

    /// <summary>Ein einzelner Datei- oder Ordnername darf keine Trenner und keine Sonderformen enthalten.</summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return false;
        }

        if (name.Contains('/') || name.Contains('\\'))
        {
            return false;
        }

        return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>
    /// Löst einen relativen Pfad gegen den Root auf. Liefert false, sobald der Pfad
    /// den Root verlassen würde - egal ob über "..", einen absoluten Pfad oder einen Symlink.
    /// </summary>
    public static bool TryResolve(string basePath, string? relativePath, out string fullPath, bool allowLinksOutside = false)
    {
        fullPath = string.Empty;

        var normalized = Normalize(relativePath);

        if (normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || Path.IsPathRooted(normalized))
        {
            return false;
        }

        if (normalized.Split('/').Any(segment => segment is ".."))
        {
            return false;
        }

        string root;
        string candidate;

        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
            candidate = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!IsInside(root, candidate))
        {
            return false;
        }

        if (!allowLinksOutside && Follow(root, candidate) is null)
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    public static bool IsInside(string root, string candidate)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(root);

        if (candidate.Equals(normalizedRoot, Comparison))
        {
            return true;
        }

        // Bei einem Wurzelpfad wie "/" oder "C:\" bleibt das Trennzeichen stehen -
        // ein weiteres anzuhängen ergäbe "//" und würde jeden Unterordner ablehnen.
        var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                     || normalizedRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;

        return candidate.StartsWith(prefix, Comparison);
    }

    /// <summary>Wo ein Pfad wirklich hinführt: derselbe Ort ohne einen Link auf dem Weg. Null, wenn sich das nicht klären lässt.</summary>
    public static string? RealPath(string fullPath)
        => Path.GetPathRoot(fullPath) is { Length: > 0 } root ? Follow(root, fullPath) : null;

    /// <summary>
    /// Folgt jedem Link auf dem Weg, nicht nur dem letzten: "Link/Datei.txt" führt genauso hinaus wie der Link selbst.
    /// Null, sobald es aus dem Root hinausgeht. Was es nicht gibt, gilt als unverdächtig (z. B. beim Anlegen).
    /// </summary>
    private static string? Follow(string root, string candidate)
    {
        // Bei "/" und "C:\" gehört das Trennzeichen zum Root.
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var rest = new Stack<string>(candidate[root.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries).Reverse());
        var current = root;

        // Ein Link kann auf den nächsten zeigen; ein Kreis endet hier.
        for (var links = 0; rest.Count > 0;)
        {
            var next = Path.Combine(current, rest.Pop());
            string? link;

            try
            {
                link = new FileInfo(next).LinkTarget;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Nicht lesbar: lieber nicht ausliefern.
                return null;
            }

            if (link is null)
            {
                current = next;
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(current, link));
            if (++links > MaxLinks || !IsInside(root, target))
            {
                return null;
            }

            // Auch der Weg zum Ziel kann über Links führen, also noch einmal von vorn.
            foreach (var segment in target[root.Length..].Split(separators, StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                rest.Push(segment);
            }

            current = root;
        }

        return current;
    }

    /// <summary>
    /// Folgt Symlinks bis zum Ziel und prüft, ob dieses noch im Root liegt.
    /// Existiert der Pfad nicht, gilt er als unverdächtig (z. B. beim Anlegen).
    /// </summary>
    public static bool IsLinkTargetInside(string root, string fullPath)
    {
        try
        {
            FileSystemInfo? target = Directory.Exists(fullPath)
                ? new DirectoryInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true)
                : File.Exists(fullPath)
                    ? new FileInfo(fullPath).ResolveLinkTarget(returnFinalTarget: true)
                    : null;

            if (target is null)
            {
                return true;
            }

            return IsInside(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), Path.GetFullPath(target.FullName));
        }
        catch (IOException)
        {
            // Kaputter Link: lieber nicht ausliefern.
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
