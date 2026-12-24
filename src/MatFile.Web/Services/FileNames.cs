using System.Text;

namespace MatFile.Web.Services;

/// <summary>
/// Namen in einer einzigen Schreibweise (NFC): ein "ü" kann ein Zeichen sein oder, wie von einem Mac, ein "u" mit den Punkten als zweitem Zeichen.
/// Beide sehen gleich aus und sind für ein Dateisystem trotzdem zwei Namen.
/// </summary>
public static class FileNames
{
    /// <summary>Ein neuer Name, wie jemand ihn eingegeben oder mitgeschickt hat.</summary>
    public static string Clean(string? name) => Composed((name ?? string.Empty).Trim());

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
