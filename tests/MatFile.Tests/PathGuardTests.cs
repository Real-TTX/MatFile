using MatFile.Web.Storage;

namespace MatFile.Tests;

/// <summary>
/// PathGuard entscheidet, ob ein Ausbruch aus einem Speicherort möglich ist -
/// die Regeln hier sind die wichtigsten der ganzen Anwendung.
/// </summary>
public class PathGuardTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("/Ordner/", "Ordner")]
    [InlineData("\\Ordner\\Datei.txt", "Ordner/Datei.txt")]
    [InlineData("///a///", "a")]
    [InlineData("Ordner /a.txt ", "Ordner /a.txt ")]
    public void Normalize_bringt_pfade_in_die_interne_form(string? input, string expected)
        => Assert.Equal(expected, PathGuard.Normalize(input));

    [Theory]
    [InlineData("a/b/c", "a/b")]
    [InlineData("a", "")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void GetParent_liefert_die_ebene_darueber(string? input, string? expected)
        => Assert.Equal(expected, PathGuard.GetParent(input));

    [Theory]
    [InlineData(null, "Datei.txt", "Datei.txt")]
    [InlineData("", "Datei.txt", "Datei.txt")]
    [InlineData("Ordner", "Datei.txt", "Ordner/Datei.txt")]
    [InlineData("/Ordner/", "/Datei.txt/", "Ordner/Datei.txt")]
    public void Combine_haengt_ohne_doppelte_trenner_an(string? path, string name, string expected)
        => Assert.Equal(expected, PathGuard.Combine(path, name));

    [Theory]
    [InlineData("Datei.txt", true)]
    [InlineData("Ordner mit Leerzeichen", true)]
    [InlineData(".versteckt", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    public void IsValidName_erkennt_unbrauchbare_namen(string name, bool expected)
        => Assert.Equal(expected, PathGuard.IsValidName(name));

    [Fact]
    public void TryResolve_bleibt_im_speicherort()
    {
        var root = CreateDirectory();

        Assert.True(PathGuard.TryResolve(root, "Unterordner/Datei.txt", out var full));
        Assert.StartsWith(root, full, StringComparison.Ordinal);
        Assert.EndsWith(Path.Combine("Unterordner", "Datei.txt"), full, StringComparison.Ordinal);
    }

    [Fact]
    public void TryResolve_ohne_pfad_liefert_den_speicherort_selbst()
    {
        var root = CreateDirectory();

        Assert.True(PathGuard.TryResolve(root, null, out var full));
        Assert.Equal(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(full));
    }

    [Theory]
    [InlineData("../draussen")]
    [InlineData("Ordner/../../draussen")]
    [InlineData("..")]
    public void TryResolve_blockiert_den_ausbruch(string relative)
    {
        var root = CreateDirectory();

        Assert.False(PathGuard.TryResolve(root, relative, out var full));
        Assert.Equal(string.Empty, full);
    }

    [Fact]
    public void TryResolve_blockiert_absolute_pfade()
    {
        var root = CreateDirectory();

        if (OperatingSystem.IsWindows())
        {
            // Ein Laufwerkspfad ist absolut und wird abgelehnt.
            Assert.False(PathGuard.TryResolve(root, "C:/Windows", out _));
            return;
        }

        // Die Pfade der Oberfläche beginnen mit "/": Normalize entfernt ihn, also ist "/etc" der Ordner "etc" im Speicherort, nie das /etc des Systems.
        Assert.True(PathGuard.TryResolve(root, "/etc", out var full));
        Assert.Equal(Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), "etc"), full);
    }

    [Fact]
    public void IsInside_erkennt_den_speicherort_selbst()
    {
        var root = Path.GetFullPath(CreateDirectory());

        Assert.True(PathGuard.IsInside(root, root));
        Assert.True(PathGuard.IsInside(root, Path.Combine(root, "Unterordner")));
        Assert.False(PathGuard.IsInside(root, Path.GetFullPath(Path.Combine(root, "..", "daneben"))));
    }

    /// <summary>
    /// Ein Speicherort darf auf der Wurzel liegen. Ohne Sonderbehandlung entstünde
    /// dort "//" als Präfix und jeder Unterordner gälte als ausserhalb.
    /// </summary>
    [Fact]
    public void IsInside_kommt_mit_einem_wurzelpfad_zurecht()
    {
        var root = OperatingSystem.IsWindows() ? "C:\\" : "/";
        var child = OperatingSystem.IsWindows() ? "C:\\storage" : "/storage";

        Assert.True(PathGuard.IsInside(root, root));
        Assert.True(PathGuard.IsInside(root, child));
    }

    [Fact]
    public void RealPath_nimmt_fehlende_pfade_wie_sie_sind()
    {
        var root = CreateDirectory();

        Assert.Equal(Path.Combine(root, "gibtsnicht.txt"), PathGuard.RealPath(Path.Combine(root, "gibtsnicht.txt")));
        Assert.True(PathGuard.TryResolve(root, "neu/gibtsnicht.txt", out _));
    }

    /// <summary>
    /// "b/.." ist nicht der Ordner, in dem "b" liegt, wenn "b" selbst ein Link ist: der Kernel folgt erst "b" und geht dann nach oben.
    /// </summary>
    [Fact]
    public void Ein_link_ueber_einen_anderen_link_und_zurueck_fuehrt_nicht_hinaus()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // Unter Windows braucht ein Link mit relativem Text besondere Rechte.
        }

        var outside = CreateDirectory();
        Directory.CreateDirectory(Path.Combine(outside, "keys"));
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "geheim");

        var root = CreateDirectory();
        File.CreateSymbolicLink(Path.Combine(root, "b"), Path.Combine(outside, "keys"));
        File.CreateSymbolicLink(Path.Combine(root, "evil"), "b/..");
        File.CreateSymbolicLink(Path.Combine(root, "evil.txt"), "b/../secret.txt");

        Assert.Equal(outside, PathGuard.RealPath(Path.Combine(root, "evil")));
        Assert.Equal(Path.Combine(outside, "secret.txt"), PathGuard.RealPath(Path.Combine(root, "evil.txt")));
        Assert.All(new[] { "b", "evil", "evil.txt", "evil/secret.txt" }, path => Assert.False(PathGuard.TryResolve(root, path, out _), path));

        // Derselbe Umweg innerhalb des Speicherorts ist erlaubt, ein Kreis führt nirgendwohin.
        Directory.CreateDirectory(Path.Combine(root, "tief", "ordner"));
        File.CreateSymbolicLink(Path.Combine(root, "ordner"), "tief/ordner");
        File.CreateSymbolicLink(Path.Combine(root, "gut"), "ordner/../datei.txt");
        File.CreateSymbolicLink(Path.Combine(root, "kreis"), "kreis");

        Assert.Equal(Path.Combine(root, "tief", "datei.txt"), PathGuard.RealPath(Path.Combine(root, "gut")));
        Assert.True(PathGuard.TryResolve(root, "gut", out _));
        Assert.False(PathGuard.TryResolve(root, "kreis", out _));
    }

    private static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "matfile-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
