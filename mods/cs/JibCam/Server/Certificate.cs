using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace JibCam.Server;

/// <summary>
/// The HTTPS certificate and access code, kept in %LOCALAPPDATA%\Jibbers\JibCam. Phones only
/// give a web page the motion sensors over HTTPS, so the mod serves the page with a self-signed
/// certificate for the PC's own addresses (the phone shows a warning once; accept it). It is made
/// again when the PC's address changes or it nears its end.
/// </summary>
internal static class Certificate
{
    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jibbers", "JibCam");

    /// <summary>This PC's IPv4 addresses on the local network, the likeliest one first.</summary>
    public static List<IPAddress> LocalAddresses()
    {
        var found = new List<(IPAddress Ip, int Rank)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties props;
            try { props = nic.GetIPProperties(); }
            catch (NetworkInformationException) { continue; }
            var gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            var virtualish = nic.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || nic.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase)
                || nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase);
            foreach (var a in props.UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = a.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // no DHCP
                var rank = (gateway ? 0 : 10) + (virtualish ? 5 : 0) + (b[0] == 192 && b[1] == 168 ? 0 : 1);
                found.Add((a.Address, rank));
            }
        }
        return found.OrderBy(f => f.Rank).Select(f => f.Ip).Distinct().ToList();
    }

    /// <summary>A short random code that must be in the page's link (keeps other people on the Wi-Fi out).</summary>
    public static string AccessCode()
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, "code.txt");
        if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: >= 6 } saved && saved.All(char.IsLetterOrDigit)) return saved;
        const string letters = "abcdefghjkmnpqrstuvwxyz23456789";
        var code = new string(Enumerable.Range(0, 6).Select(_ => letters[RandomNumberGenerator.GetInt32(letters.Length)]).ToArray());
        File.WriteAllText(path, code);
        return code;
    }

    /// <summary>The certificate for <paramref name="addresses"/>: the saved one if it covers them all, else a new one.</summary>
    public static X509Certificate2 For(IReadOnlyList<IPAddress> addresses, Action<string> log)
    {
        Directory.CreateDirectory(Folder);
        var pfx = Path.Combine(Folder, "jibcam.pfx");
        if (File.Exists(pfx))
        {
            try
            {
                var saved = Load(File.ReadAllBytes(pfx));
                var names = Covered(saved);
                if (saved.NotAfter > DateTime.Now.AddDays(14) && addresses.All(a => names.Contains(a.ToString()))) return saved;
                saved.Dispose();
            }
            catch (CryptographicException e)
            {
                log($"the saved certificate couldn't be read ({e.Message}): making a new one");
            }
        }
        var made = Make(addresses);
        File.WriteAllBytes(pfx, made);
        log($"made a new HTTPS certificate for {string.Join(", ", addresses)} (your phone will warn about it once: accept it)");
        return Load(made);
    }

    // On Windows the TLS stack needs the key in a key container, not an ephemeral one: load it from PFX bytes.
    static X509Certificate2 Load(byte[] pfx) => new(pfx, (string?)null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);

    static HashSet<string> Covered(X509Certificate2 cert)
    {
        var names = new HashSet<string>();
        foreach (var ext in cert.Extensions)
        {
            if (ext is not X509SubjectAlternativeNameExtension san) continue;
            foreach (var ip in san.EnumerateIPAddresses()) names.Add(ip.ToString());
        }
        return names;
    }

    static byte[] Make(IReadOnlyList<IPAddress> addresses)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Jibbers Jib Cam", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var a in addresses) san.AddIpAddress(a);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName.ToLowerInvariant());
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        // Apple devices refuse server certificates without serverAuth or valid for more than 825 days.
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(397));
        return cert.Export(X509ContentType.Pfx);
    }
}
