using System.Text;
using MatUi.Razor;

namespace MatFile.Web.Services;

/// <summary>
/// Der Icon-Sprite jeder Seite: der des Toolkits (Paket MatUi) und die wenigen Icons, die nur MatFile hat (Resources/app-icons.svg).
/// Er steht im HTML, damit <c>&lt;use href="#mat-i-..."&gt;</c> ohne weitere Anfrage klappt.
/// </summary>
public sealed class UiSprite
{
    public UiSprite(IWebHostEnvironment environment)
    {
        using var app = typeof(UiSprite).Assembly.GetManifestResourceStream("MatFile.Web.app-icons.svg")
            ?? throw new InvalidOperationException("app-icons.svg fehlt in der Assembly.");
        using var toolkit = environment.WebRootFileProvider.GetFileInfo(UiAssets.Sprite).CreateReadStream();
        Html = Read(toolkit) + Read(app);
    }

    public string Html { get; }

    private static string Read(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
