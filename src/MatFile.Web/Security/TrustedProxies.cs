using System.Net;
using Microsoft.AspNetCore.Builder;

namespace MatFile.Web.Security;

/// <summary>
/// Wem MatFile glaubt, von welcher Adresse eine Anfrage kommt (X-Forwarded-For, X-Forwarded-Proto): einem Reverse-Proxy auf demselben Gerät
/// oder im eigenen Netz. Steht er woanders, nennt ihn <c>MATFILE_TRUSTED_PROXIES</c> (Adressen und Netze, durch Komma oder Leerzeichen getrennt).
/// Ohne diese Grenze gäbe sich jeder von außen eine beliebige Adresse - an der Bremse der Anmeldung vorbei.
/// </summary>
public sealed record TrustedProxies(IReadOnlyList<IPAddress> Addresses, IReadOnlyList<IPNetwork> Networks, IReadOnlyList<string> Unreadable)
{
    public const string Variable = "MATFILE_TRUSTED_PROXIES";

    /// <summary>Das eigene Gerät, private Netze (auch die von Docker), das Netz von Tailscale und CGNAT, dazu die Gegenstücke in IPv6.</summary>
    private static readonly string[] OwnNetworks =
    [
        "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10",
        "::1/128", "fc00::/7", "fe80::/10"
    ];

    public static TrustedProxies Parse(string? setting)
    {
        var addresses = new List<IPAddress>();
        var networks = OwnNetworks.Select(IPNetwork.Parse).ToList();
        var unreadable = new List<string>();

        foreach (var entry in (setting ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (IPAddress.TryParse(entry, out var address))
            {
                addresses.Add(address);
            }
            else if (IPNetwork.TryParse(entry, out var network))
            {
                networks.Add(network);
            }
            else
            {
                unreadable.Add(entry);
            }
        }

        return new TrustedProxies(addresses, networks, unreadable);
    }

    public void ApplyTo(ForwardedHeadersOptions options)
    {
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();

        foreach (var address in Addresses)
        {
            options.KnownProxies.Add(address);
        }

        foreach (var network in Networks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }
}
