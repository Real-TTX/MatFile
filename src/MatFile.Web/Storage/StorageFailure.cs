using System.Net.Sockets;
using System.Xml;
using FluentFTP.Exceptions;
using Renci.SshNet.Common;

namespace MatFile.Web.Storage;

/// <summary>
/// Was hinter einem Fehler beim Zugriff auf einen Speicherort steckt. Die Anbieter übersetzen das Übliche selbst in eine <see cref="StorageException"/>;
/// mitten in einer Übertragung kommt aber an, was die jeweilige Bibliothek wirft.
/// </summary>
public static class StorageFailure
{
    /// <summary>Der Code wie bei einer <see cref="StorageException"/>, oder null, wenn der Fehler nichts mit einem Speicherort zu tun hat.</summary>
    public static string? CodeOf(Exception exception) => exception switch
    {
        StorageException storage => storage.Code,
        AggregateException { InnerException: { } inner } => CodeOf(inner),
        UnauthorizedAccessException or SftpPermissionDeniedException => "access_denied",
        FileNotFoundException or DirectoryNotFoundException or SftpPathNotFoundException => "not_found",
        // Was der Filter von FluentFTP ablehnt, lehnt er auch beim nächsten Mal ab: das ist keine Störung.
        PathTooLongException or FtpSanitizeException => "invalid_name",
        IOException io when IsDiskFull(io) => "space_full",
        FtpCommandException { CompletionCode: "452" or "552" } => "space_full",
        // 550 heißt auch "gibt es nicht" - das haben die Anbieter aber gerade erst geprüft.
        FtpCommandException { CompletionCode: "550" or "553" } => "access_denied",
        IOException or SocketException or TimeoutException or HttpRequestException or SshException or FtpException
            or XmlException or UriFormatException => "root_unavailable",
        _ => null
    };

    /// <summary>ENOSPC und EDQUOT unter Linux, ERROR_DISK_FULL und ERROR_HANDLE_DISK_FULL unter Windows.</summary>
    private static bool IsDiskFull(IOException exception)
        => (exception.HResult & 0xFFFF) is var number && (OperatingSystem.IsWindows() ? number is 112 or 39 : number is 28 or 122);
}
