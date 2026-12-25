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
    public static bool TryResolve(string basePath, string? relativePath, out string fullPath)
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

        // Verglichen werden die wirklichen Orte: ein Link irgendwo auf dem Weg führt genauso hinaus wie "..".
        if (RealPath(root) is not { } realRoot || RealPath(candidate) is not { } realCandidate || !IsInside(realRoot, realCandidate))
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

    /// <summary>
    /// Wo ein Pfad wirklich hinführt: derselbe Ort ohne einen Link auf dem Weg. Null, wenn sich das nicht klären lässt.
    /// Gegangen wird wie im Kernel, Abschnitt für Abschnitt: ".." im Text eines Links verlässt den Ordner, in dem man gerade wirklich steht.
    /// Den Text vorher zu kürzen, machte aus "b/.." nichts - auch dann, wenn "b" selbst ein Link nach draußen ist.
    /// Was es nicht gibt, gilt als unverdächtig (z. B. beim Anlegen).
    /// </summary>
    public static string? RealPath(string fullPath)
    {
        var current = Path.GetPathRoot(fullPath);

        if (string.IsNullOrEmpty(current))
        {
            return null;
        }

        var rest = new Stack<string>();
        Push(rest, fullPath[current.Length..]);

        // Ein Link kann auf den nächsten zeigen; ein Kreis endet hier.
        for (var links = 0; rest.TryPop(out var segment);)
        {
            if (segment is ".")
            {
                continue;
            }

            if (segment is "..")
            {
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var next = Path.Combine(current, segment);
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

            if (++links > MaxLinks)
            {
                return null;
            }

            // Ein absolutes Ziel beginnt wieder oben, ein relatives in dem Ordner, in dem der Link liegt.
            if (Path.GetPathRoot(link) is { Length: > 0 } root)
            {
                current = root;
                link = link[root.Length..];
            }

            Push(rest, link);
        }

        return current;
    }

    private static void Push(Stack<string> rest, string path)
    {
        foreach (var segment in path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            rest.Push(segment);
        }
    }
}
