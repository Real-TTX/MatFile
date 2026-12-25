using System.Text;
using MatFile.Web.Storage;

namespace MatFile.Web.Services;

/// <summary>
/// Namen in einer einzigen Schreibweise (NFC): ein "ü" kann ein Zeichen sein oder, wie von einem Mac, ein "u" mit den Punkten als zweitem Zeichen.
/// Beide sehen gleich aus und sind für ein Dateisystem trotzdem zwei Namen.
/// </summary>
public static class FileNames
{
    /// <summary>Ein neuer Name, wie jemand ihn eingegeben oder mitgeschickt hat.</summary>
    public static string Clean(string? name) => Composed((name ?? string.Empty).Trim());

    /// <summary>
    /// Führt der Pfad eines Eintrags wieder zu ihm? Unter Linux darf ein Name einen Backslash enthalten, in einem Pfad ist er ein Trenner:
    /// "Fotos\a.jpg" bekäme den Pfad von "a.jpg" im Ordner "Fotos", und jede Aktion träfe diese andere Datei.
    /// </summary>
    public static bool LeadsBack(StorageEntry entry)
        => entry.Path.Length == 0 || entry.Path[(entry.Path.LastIndexOf('/') + 1)..] == entry.Name;

    /// <summary>Zum Vergleichen; wie ein Eintrag wirklich heißt, bleibt, wie es ist.</summary>
    public static string Composed(string name)
    {
        try
        {
            return name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Kein gültiges Unicode, wie es auf alten Datenträgern vorkommt.
            return name;
        }
    }
}
