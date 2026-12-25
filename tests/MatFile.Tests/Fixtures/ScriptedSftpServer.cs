using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MatFile.Tests.Fixtures;

/// <summary>
/// Ein kleiner SFTP-Server auf 127.0.0.1 mit Dateien im Speicher; jedes Kennwort stimmt. Von SSH kann er genau ein Verfahren je Schritt, sonst
/// benimmt er sich wie OpenSSH: ein gewöhnliches Umbenennen ersetzt nichts, rmdir nimmt nur leere Ordner, und warum etwas nicht geht, sagt er
/// nicht. Was echte Server nur an schlechten Tagen tun, schreibt <see cref="Answer"/> vor.
/// </summary>
internal sealed class ScriptedSftpServer : IAsyncDisposable
{
    public const uint Ok = 0, NotFound = 2, Denied = 3, Failure = 4;

    private const uint EndOfFile = 1, Unsupported = 8;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ECDsa _hostKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ConcurrentBag<Connection> _connections = [];
    private readonly Task _accepting;
    private readonly bool _ignoresCase;

    /// <summary>Eine Datei, ein Ordner (<see cref="Content"/> ist null) oder ein Link.</summary>
    public sealed record Entry(byte[]? Content, string? LeadsTo = null);

    /// <param name="ignoresCase">Wie macOS, Windows und manche Freigabe hinter einem Linux-Server.</param>
    public ScriptedSftpServer(bool ignoresCase = false)
    {
        _ignoresCase = ignoresCase;
        Entries = new(ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Alles, was es gibt, nach vollem Pfad. Die Wurzel gibt es immer.</summary>
    public ConcurrentDictionary<string, Entry> Entries { get; }

    /// <summary>Kennt der Server posix-rename@openssh.com?</summary>
    public bool HasPosixRename { get; set; } = true;

    /// <summary>Löst realpath auch die Schreibweise auf, wie Windows?</summary>
    public bool ResolvesCase { get; set; }

    /// <summary>Aufruf und Pfad; null überlässt die Antwort dem Server. Eine Ausnahme trennt die Verbindung.</summary>
    public Func<string, string, uint?> Answer { get; set; } = (_, _) => null;

    /// <summary>Alles, was etwas ändert, der Reihe nach, etwa "rename /a /b".</summary>
    public ConcurrentQueue<string> Changes { get; } = new();

    public int Logins => _connections.Count;

    public ScriptedSftpServer File(string path, string content = "") => Add(path, new(Encoding.UTF8.GetBytes(content)));
    public ScriptedSftpServer Folder(string path) => Add(path, new(null));
    public ScriptedSftpServer Link(string path, string target) => Add(path, new(null, target));
    public string? ContentOf(string path) => Entries.TryGetValue(path, out var entry) && entry.Content is { } content ? Encoding.UTF8.GetString(content) : null;

    /// <summary>Beendet den SFTP-Dienst auf allen Verbindungen, ohne sie zu trennen.</summary>
    public void CloseChannels()
    {
        foreach (var connection in _connections)
        {
            connection.CloseChannel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();

        foreach (var connection in _connections)
        {
            connection.Dispose();
        }

        await _accepting;
        _hostKey.Dispose();
    }

    private ScriptedSftpServer Add(string path, Entry entry)
    {
        Entries[path] = entry;
        return this;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var connection = new Connection(this, await _listener.AcceptTcpClientAsync());
                _connections.Add(connection);
                _ = Task.Factory.StartNew(connection.Run, TaskCreationOptions.LongRunning);
            }
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // Schluss.
        }
    }

    // ---------------------------------------------------------------- Dateien

    private static string ParentOf(string path) => path.LastIndexOf('/') is > 0 and var cut ? path[..cut] : "/";

    private bool IsFolder(string path) => path == "/" || (Entries.TryGetValue(path, out var entry) && entry is { Content: null, LeadsTo: null });

    private IEnumerable<string> ChildrenOf(string folder) => Entries.Keys.Where(path => string.Equals(ParentOf(path), folder, _ignoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Order();

    /// <summary>Wohin ein Pfad führt. Nur sein letztes Stück darf fehlen, sonst null.</summary>
    private string? RealPath(string path)
    {
        var current = "/";
        var rest = new Queue<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != "."));

        while (rest.TryDequeue(out var segment))
        {
            var next = current == "/" ? $"/{segment}" : $"{current}/{segment}";

            if (Entries.TryGetValue(next, out var entry))
            {
                current = entry.LeadsTo is { } target ? RealPath(target) ?? next : ResolvesCase ? Entries.Keys.First(key => key.Equals(next, StringComparison.OrdinalIgnoreCase)) : next;
            }
            else if (rest.Count == 0)
            {
                current = next;
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>Der Eintrag selbst: nur der Weg zu ihm darf über Links führen.</summary>
    private string PlaceOf(string path) => path == "/" ? path : $"{(RealPath(ParentOf(path)) ?? ParentOf(path)).TrimEnd('/')}{path[path.LastIndexOf('/')..]}";

    private uint Rename(string from, string to, bool replace)
    {
        (from, to) = (PlaceOf(from), PlaceOf(to));

        if (!Entries.ContainsKey(from) || !IsFolder(ParentOf(to)))
        {
            return NotFound;
        }

        var isItself = Entries.Comparer.Equals(from, to);

        if (Entries.ContainsKey(to) && (!replace || (!isItself && IsFolder(to))))
        {
            return Failure;
        }

        foreach (var path in Entries.Keys.Where(path => path == from || path.StartsWith(from + '/', StringComparison.Ordinal)).ToList())
        {
            Entries.TryRemove(path, out var entry);
            Entries.TryRemove(to + path[from.Length..], out _);
            Entries[to + path[from.Length..]] = entry!;
        }

        return Ok;
    }

    private uint Remove(string path, bool folder)
    {
        path = PlaceOf(path);

        if (!Entries.ContainsKey(path))
        {
            return NotFound;
        }

        return IsFolder(path) != folder || (folder && ChildrenOf(path).Any()) || !Entries.TryRemove(path, out _) ? Failure : Ok;
    }

    // ---------------------------------------------------------------- Eine Verbindung

    private sealed class Connection(ScriptedSftpServer server, TcpClient client) : IDisposable
    {
        private const string Version = "SSH-2.0-Scripted";

        private readonly NetworkStream _stream = client.GetStream();
        private readonly Lock _sending = new();
        private readonly Dictionary<string, (string Path, bool Listed)> _handles = [];
        private Sealing? _in, _out;
        private uint _channel;
        private bool _closed;

        /// <summary>aes128-gcm@openssh.com: die Länge bleibt lesbar, der Zähler steckt im hinteren Teil des IV.</summary>
        private sealed class Sealing(byte[] key, byte[] iv)
        {
            public AesGcm Cipher { get; } = new(key, 16);

            public byte[] NextNonce()
            {
                var nonce = iv.ToArray();
                BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(4), BinaryPrimitives.ReadUInt64BigEndian(iv.AsSpan(4)) + 1);
                return nonce;
            }
        }

        public void Dispose() => client.Dispose();

        public void CloseChannel()
        {
            lock (_sending)
            {
                if (!_closed)
                {
                    _closed = true;
                    Send(new Writer(96).Number(_channel));
                    Send(new Writer(97).Number(_channel));
                }
            }
        }

        public void Run()
        {
            try
            {
                Greet();
                var sftp = new List<byte>();

                while (Receive() is var message && message.Type != 1)
                {
                    Handle(message, sftp);
                }
            }
            catch (Exception)
            {
                // Der Client ist weg, oder Answer will, dass er es ist.
            }

            client.Dispose();
        }

        private void Greet()
        {
            _stream.Write(Encoding.ASCII.GetBytes($"{Version}\r\n"));
            var theirs = new StringBuilder();

            while (_stream.ReadByte() is var next and not '\n')
            {
                theirs.Append(next < 0 ? throw new EndOfStreamException() : (char)next);
            }

            var offer = new Writer(20).Raw(new byte[16]);

            foreach (var names in new[] { "ecdh-sha2-nistp256", "ecdsa-sha2-nistp256", "aes128-gcm@openssh.com", "aes128-gcm@openssh.com", "hmac-sha2-256", "hmac-sha2-256", "none", "none", "", "" })
            {
                offer.Text(names);
            }

            var ourOffer = offer.Raw([0]).Number(0).ToArray();
            Send(ourOffer);
            var theirOffer = Receive();

            using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var theirPoint = Receive().Bytes();
            using var peer = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = theirPoint[1..33], Y = theirPoint[33..] }
            });

            var ourPoint = PointOf(ecdh.ExportParameters(false).Q);
            var secret = new Writer().BigNumber(ecdh.DeriveRawSecretAgreement(peer.PublicKey)).ToArray();
            var hostKey = new Writer().Text("ecdsa-sha2-nistp256").Text("nistp256").Bytes(PointOf(server._hostKey.ExportParameters(false).Q)).ToArray();

            var hash = SHA256.HashData(new Writer()
                .Text(theirs.ToString().TrimEnd('\r')).Text(Version).Bytes(theirOffer.All).Bytes(ourOffer)
                .Bytes(hostKey).Bytes(theirPoint).Bytes(ourPoint).Raw(secret).ToArray());

            var signature = server._hostKey.SignData(hash, HashAlgorithmName.SHA256);
            Send(new Writer(31).Bytes(hostKey).Bytes(ourPoint)
                .Bytes(new Writer().Text("ecdsa-sha2-nistp256").Bytes(new Writer().BigNumber(signature[..32]).BigNumber(signature[32..]).ToArray()).ToArray()));
            Send(new Writer(21));
            byte[] Derive(char use) => SHA256.HashData([.. secret, .. hash, (byte)use, .. hash]);
            _out = new(Derive('D')[..16], Derive('B')[..12]);

            Receive();
            _in = new(Derive('C')[..16], Derive('A')[..12]);
        }

        private static byte[] PointOf(ECPoint point) => [4, .. point.X!, .. point.Y!];

        private void Handle(Reader message, List<byte> sftp)
        {
            switch (message.Type)
            {
                case 5:
                    Send(new Writer(6).Text(message.Text()));
                    break;
                case 50:
                    message.Text();
                    message.Text();
                    Send(message.Text() == "none" ? new Writer(51).Text("password").Raw([0]) : new Writer(52));
                    break;
                case 90:
                    message.Text();
                    _channel = message.Number();
                    Send(new Writer(91).Number(_channel).Number(0).Number(int.MaxValue).Number(32 * 1024));
                    break;
                case 98:
                    Send(new Writer(99).Number(_channel));
                    break;
                case 94:
                    message.Number();
                    sftp.AddRange(message.Bytes());

                    while (sftp.Count >= 4 && BinaryPrimitives.ReadInt32BigEndian(sftp.Take(4).ToArray()) is var length && sftp.Count >= 4 + length)
                    {
                        var request = new Reader(sftp.GetRange(4, length).ToArray());
                        sftp.RemoveRange(0, 4 + length);

                        // Zwei Verbindungen arbeiten hier auf denselben Dateien.
                        lock (server.Entries)
                        {
                            var answer = Serve(request).ToArray();
                            Send(new Writer(94).Number(_channel).Bytes(new Writer().Bytes(answer).ToArray()));
                        }
                    }

                    break;
                case 97:
                    CloseChannel();
                    break;
            }
        }

        // ---------------------------------------------------------------- SFTP, Version 3

        private Writer Serve(Reader request)
        {
            if (request.Type == 1)
            {
                var greeting = new Writer(2).Number(3);
                return server.HasPosixRename ? greeting.Text("posix-rename@openssh.com").Text("1") : greeting;
            }

            var id = request.Number();
            var subject = request.Text();

            return request.Type switch
            {
                3 => Open(id, subject, request.Number()),
                4 => Status(id, Ask("close", _handles[subject].Path) ?? Ok),
                5 => Read(id, _handles[subject].Path, request.LongNumber(), request.Number()),
                6 => Write(id, _handles[subject].Path, request.LongNumber(), request.Bytes()),
                7 or 17 => Describe(id, subject),
                8 => Describe(id, _handles[subject].Path),
                11 => Status(id, Ask("opendir", subject)) ?? Handle(id, server.RealPath(subject)!),
                12 => List(id, subject),
                13 => Change(id, "remove", subject, () => server.Remove(subject, folder: false)),
                14 => Change(id, "mkdir", subject, () => server.Entries.TryAdd(server.PlaceOf(subject), new(null)) ? Ok : Failure),
                15 => Change(id, "rmdir", subject, () => server.Remove(subject, folder: true)),
                16 => Status(id, Ask("realpath", subject)) ?? (server.RealPath(subject) is { } real ? Names(id, [real]) : Status(id, NotFound)),
                18 => Rename(id, "rename", subject, request.Text()),
                200 when subject == "posix-rename@openssh.com" => Rename(id, "posix-rename", request.Text(), request.Text()),
                _ => Status(id, Unsupported)
            };
        }

        private uint? Ask(string call, string path) => server.Answer(call, path);

        private Writer Change(uint id, string call, string path, Func<uint> work)
        {
            server.Changes.Enqueue($"{call} {path}");
            return Status(id, Ask(call, path) ?? work());
        }

        private Writer Rename(uint id, string call, string from, string to)
        {
            server.Changes.Enqueue($"{call} {from} {to}");
            return Status(id, Ask(call, from) ?? server.Rename(from, to, replace: call == "posix-rename"));
        }

        private Writer Open(uint id, string path, uint flags)
        {
            const uint create = 0x8, truncate = 0x10, exclusive = 0x20;
            var answer = Ask("open", path);
            var real = server.RealPath(path);
            var isThere = real is not null && server.Entries.ContainsKey(real);

            answer ??= real is null || (!isThere && (flags & create) == 0) ? NotFound
                : server.IsFolder(real) || (isThere && (flags & exclusive) != 0) ? Failure
                : null;

            if (answer is not null)
            {
                return Status(id, answer.Value);
            }

            if (!isThere || (flags & truncate) != 0)
            {
                server.Entries[real!] = new([]);
            }

            return Handle(id, real!);
        }

        private Writer Handle(uint id, string path)
        {
            var handle = $"h{_handles.Count}";
            _handles[handle] = (path, false);
            return new Writer(102).Number(id).Text(handle);
        }

        private Writer Read(uint id, string path, long offset, uint count)
        {
            var content = server.Entries[path].Content!;
            return Status(id, Ask("read", path) ?? (offset >= content.Length ? EndOfFile : null))
                   ?? new Writer(103).Number(id).Bytes(content.AsSpan((int)offset, (int)Math.Min(count, content.Length - offset)).ToArray());
        }

        private Writer Write(uint id, string path, long offset, byte[] data)
        {
            if (Ask("write", path) is { } answer)
            {
                return Status(id, answer);
            }

            server.Entries[path] = new([.. server.Entries[path].Content!.AsSpan(0, (int)offset), .. data]);
            return Status(id, Ok);
        }

        private Writer Describe(uint id, string path)
            => Status(id, Ask("stat", path) ?? (path == "/" || server.Entries.ContainsKey(server.PlaceOf(path)) ? null : NotFound))
               ?? Attributes(new Writer(105).Number(id), server.PlaceOf(path));

        private Writer List(uint id, string handle)
        {
            var (path, listed) = _handles[handle];
            _handles[handle] = (path, true);
            return listed ? Status(id, EndOfFile) : Names(id, [$"{path}/.", $"{path}/..", .. server.ChildrenOf(path)], onlyNames: true);
        }

        private Writer Names(uint id, List<string> paths, bool onlyNames = false)
        {
            var answer = new Writer(104).Number(id).Number((uint)paths.Count);

            foreach (var path in paths)
            {
                Attributes(answer.Text(onlyNames ? path[(path.LastIndexOf('/') + 1)..] : path).Text(path), path);
            }

            return answer;
        }

        private Writer Attributes(Writer writer, string path)
        {
            var entry = server.Entries.GetValueOrDefault(path) ?? new Entry(null);
            var mode = entry.LeadsTo is not null ? 0xA1FFu : entry.Content is null ? 0x41EDu : 0x81A4u;
            return writer.Number(0x1 | 0x4 | 0x8).LongNumber(entry.Content?.Length ?? 0).Number(mode).Number(1_000_000_000).Number(1_000_000_000);
        }

        private static Writer Status(uint id, uint code) => new Writer(101).Number(id).Number(code).Text(code == Ok ? "Success" : "Failure").Text("");

        private static Writer? Status(uint id, uint? code) => code is null ? null : Status(id, code.Value);

        // ---------------------------------------------------------------- SSH-Pakete

        private void Send(Writer message) => Send(message.ToArray());

        private void Send(byte[] payload)
        {
            lock (_sending)
            {
                // Verschlüsselt zählt die Länge nicht mit, wenn auf ganze Blöcke aufgefüllt wird.
                var (block, counted) = _out is null ? (8, 5) : (16, 1);
                var padding = block - ((counted + payload.Length) % block);
                padding += padding < 4 ? block : 0;

                byte[] body = [(byte)padding, .. payload, .. new byte[padding]];
                var length = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(length, body.Length);
                var tag = Array.Empty<byte>();

                if (_out is not null)
                {
                    tag = new byte[16];
                    _out.Cipher.Encrypt(_out.NextNonce(), body.ToArray(), body, tag, length);
                }

                _stream.Write([.. length, .. body, .. tag]);
            }
        }

        private Reader Receive()
        {
            var length = new byte[4];
            _stream.ReadExactly(length);
            var body = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
            _stream.ReadExactly(body);

            if (_in is not null)
            {
                var tag = new byte[16];
                _stream.ReadExactly(tag);
                _in.Cipher.Decrypt(_in.NextNonce(), body.ToArray(), tag, body, length);
            }

            return new(body[1..^body[0]]);
        }
    }

    /// <summary>Eine Nachricht beim Lesen: Zahlen mit dem höchsten Byte zuerst, Texte mit ihrer Länge davor.</summary>
    private sealed class Reader(byte[] all)
    {
        private int _next = 1;

        public byte[] All => all;
        public byte Type => all[0];

        public uint Number() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
        public long LongNumber() => BinaryPrimitives.ReadInt64BigEndian(Take(8));
        public byte[] Bytes() => Take((int)Number());
        public string Text() => Encoding.UTF8.GetString(Bytes());

        private byte[] Take(int count) => all[_next..(_next += count)];
    }

    /// <summary>Dasselbe beim Schreiben.</summary>
    private sealed class Writer(params byte[] start)
    {
        private readonly List<byte> _bytes = [.. start];

        public Writer Raw(byte[] bytes)
        {
            _bytes.AddRange(bytes);
            return this;
        }

        public Writer Number(uint value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            return Raw(bytes);
        }

        public Writer LongNumber(long value)
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            return Raw(bytes);
        }

        public Writer Bytes(byte[] bytes) => Number((uint)bytes.Length).Raw(bytes);
        public Writer Text(string text) => Bytes(Encoding.UTF8.GetBytes(text));
        public Writer BigNumber(byte[] bytes) => Bytes(new BigInteger(bytes, isUnsigned: true, isBigEndian: true).ToByteArray(isBigEndian: true));
        public byte[] ToArray() => [.. _bytes];
    }
}
