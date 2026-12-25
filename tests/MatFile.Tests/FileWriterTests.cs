using FluentFTP;
using FluentFTP.Exceptions;
using MatFile.Web.Services;
using MatFile.Web.Storage;

namespace MatFile.Tests;

/// <summary>Verweigert ein Server das Umbenennen, oder war er nur gerade nicht zu erreichen?</summary>
public sealed class FileWriterTests
{
    [Fact]
    public void A_refusal_is_not_a_failure()
    {
        foreach (var refusal in new Exception[]
                 {
                     StorageException.AccessDenied(), StorageException.ReadOnly(), new UnauthorizedAccessException(),
                     new StorageException("remote_error", "405 Method Not Allowed"), new StorageException("remote_error", "501 Not Implemented"),
                     Ftp("550"), Ftp("502"), Ftp("553")
                 })
        {
            Assert.True(FileWriter.IsRefusal(refusal), refusal.Message);
        }

        foreach (var failure in new Exception[]
                 {
                     new StorageException("remote_error", "502 Bad Gateway"), new StorageException("connection_failed", "weg"), StorageException.Locked("a.txt"),
                     new TimeoutException(), new HttpRequestException(), new IOException(), Ftp("421"), Ftp("450"), Ftp("552")
                 })
        {
            Assert.False(FileWriter.IsRefusal(failure), failure.Message);
        }
    }

    private static FtpCommandException Ftp(string code) => new(code, code);
}
