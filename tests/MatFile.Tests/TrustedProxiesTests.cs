using System.Net;
using MatFile.Web.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MatFile.Tests;

/// <summary>Wer die Adresse einer Anfrage nennen darf (X-Forwarded-For).</summary>
public sealed class TrustedProxiesTests
{
    [Theory]
    // Ein Proxy auf dem Gerät, im Docker-Netz, im Heimnetz, über Tailscale; IPv4 kommt an einem Dual-Stack-Socket als IPv6 an.
    [InlineData("127.0.0.1", true)]
    [InlineData("::ffff:172.17.0.1", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("100.100.1.2", true)]
    [InlineData("::1", true)]
    [InlineData("fd00::5", true)]
    // Genannt in der Einstellung.
    [InlineData("203.0.113.7", true)]
    [InlineData("::ffff:198.51.100.20", true)]
    // Jeder andere.
    [InlineData("203.0.113.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public async Task Only_a_known_proxy_names_the_address(string from, bool isKnown)
    {
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        TrustedProxies.Parse("203.0.113.7, 198.51.100.0/24").ApplyTo(options);

        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(from);
        http.Request.Scheme = "http";
        http.Request.Headers["X-Forwarded-For"] = "192.0.2.99";
        http.Request.Headers["X-Forwarded-Proto"] = "https";
        await new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options)).Invoke(http);

        Assert.Equal(isKnown ? "192.0.2.99" : from, http.Connection.RemoteIpAddress.ToString());
        Assert.Equal(isKnown ? "https" : "http", http.Request.Scheme);
    }

    [Fact]
    public void What_cannot_be_read_is_named()
        => Assert.Equal(["proxy.example.com", "10.0.0.0/99"], TrustedProxies.Parse("proxy.example.com 10.0.0.0/99;203.0.113.7").Unreadable);
}
