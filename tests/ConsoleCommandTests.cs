using System.Text;
using OC2SakuraRelay;

namespace ConsoleCommandTests;

internal static class Program
{
    private static int _checks;
    private const string Canary = "never-print-this-console-secret-938471";

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok) throw new Exception("FAILED: " + what);
        Console.WriteLine("PASS " + what);
    }

    public static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        BasicCommands();
        JoinAndPrivacy();
        HostAndTestValidation();
        EndpointValidation();
        Console.WriteLine();
        Console.WriteLine("ALL " + _checks + " CONSOLE COMMAND CHECKS PASSED");
        return 0;
    }

    private static RelayConsoleCommand Parse(string text) => RelayConsoleParser.Parse(text);

    private static bool NoCanary(RelayConsoleCommand c)
        => !(c.DisplayLine ?? "").Contains(Canary) && !(c.Error ?? "").Contains(Canary);

    private static void BasicCommands()
    {
        Check(Parse(null).Kind == RelayConsoleCommandKind.Empty, "null input is empty");
        Check(Parse("   \t ").Kind == RelayConsoleCommandKind.Empty, "whitespace input is empty");
        Check(Parse("/oc2r").Kind == RelayConsoleCommandKind.Help, "bare /oc2r shows help");
        Check(Parse("  /oc2r help  ").Kind == RelayConsoleCommandKind.Help, "trimmed help command");
        Check(Parse("/oc2r ?").Kind == RelayConsoleCommandKind.Help, "question-mark help alias");
        Check(Parse("/oc2r status").Kind == RelayConsoleCommandKind.Status, "status command");
        Check(Parse("OC2R STATUS").Kind == RelayConsoleCommandKind.Status, "prefix slash is optional and commands are case-insensitive");
        Check(Parse("/oc2r route auto").Kind == RelayConsoleCommandKind.RouteAuto, "route auto");
        Check(Parse("/oc2r route SAKURA").Kind == RelayConsoleCommandKind.RouteSakura, "route sakura is case-insensitive");
        Check(Parse("/oc2r route p2p").Kind == RelayConsoleCommandKind.RouteP2P, "route p2p");
        RelayConsoleCommand badRoute = Parse("/oc2r route " + Canary);
        Check(badRoute.Kind == RelayConsoleCommandKind.Unknown && !string.IsNullOrEmpty(badRoute.Error) && NoCanary(badRoute),
            "invalid route argument is rejected without echoing it");
        Check(RelayConsoleParser.HelpText.Contains("F8") && RelayConsoleParser.HelpText.Contains("丢包率优先")
              && RelayConsoleParser.HelpText.Contains("/oc2r route p2p"), "help explains F8, loss priority and manual route p2p");
    }

    private static void JoinAndPrivacy()
    {
        RelayConsoleCommand join = Parse("  /OC2R   JOIN   relay.example.com:23456   " + Canary + "  ");
        Check(join.Kind == RelayConsoleCommandKind.Join && join.TunnelAddress == "relay.example.com:23456"
              && join.HostName == "relay.example.com" && join.Port == 23456 && join.Secret == Canary,
            "valid join keeps the real secret only in the non-display field");
        Check(join.DisplayLine == "/oc2r join relay.example.com:23456 ********" && NoCanary(join),
            "join display line masks the shared secret");
        Check(Parse("/oc2r join [2001:db8::1]:23456 " + Canary).HostName == "2001:db8::1", "bracketed IPv6 join endpoint accepted");
        Check(Parse("/oc2r join 127.0.0.1:1 " + new string('x', 12)).Kind == RelayConsoleCommandKind.Join, "12-character secret accepted");
        Check(Parse("/oc2r join 127.0.0.1:1 " + new string('x', 256)).Kind == RelayConsoleCommandKind.Join, "256-character secret accepted");
        RelayConsoleCommand shortSecret = Parse("/oc2r join relay.example.com:23456 short-" + Canary.Substring(Canary.Length - 5));
        Check(shortSecret.Kind == RelayConsoleCommandKind.Join && !string.IsNullOrEmpty(shortSecret.Error) && shortSecret.DisplayLine.Contains("********") && NoCanary(shortSecret),
            "short secret is rejected and not echoed");
        RelayConsoleCommand tooLong = Parse("/oc2r join relay.example.com:23456 " + new string('x', 257));
        Check(tooLong.Kind == RelayConsoleCommandKind.Join && !string.IsNullOrEmpty(tooLong.Error), "257-character secret rejected");
        RelayConsoleCommand missing = Parse("/oc2r join relay.example.com:23456");
        Check(missing.Kind == RelayConsoleCommandKind.Join && missing.Secret == null && !string.IsNullOrEmpty(missing.Error), "join without secret is rejected");
        RelayConsoleCommand badEndpoint = Parse("/oc2r join not-an-endpoint " + Canary);
        Check(badEndpoint.Kind == RelayConsoleCommandKind.Join && !string.IsNullOrEmpty(badEndpoint.Error) && NoCanary(badEndpoint),
            "invalid join endpoint is rejected without echoing the secret");
        RelayConsoleCommand unknownSub = Parse("/oc2r " + Canary + " arg");
        Check(unknownSub.Kind == RelayConsoleCommandKind.Unknown && NoCanary(unknownSub), "unknown subcommand is hidden, not echoed");
        RelayConsoleCommand rawSecret = Parse(Canary + " arg");
        Check(rawSecret.Kind == RelayConsoleCommandKind.Unknown && NoCanary(rawSecret), "non-command input containing a possible secret is hidden");
    }

    private static void HostAndTestValidation()
    {
        RelayConsoleCommand host = Parse("/oc2r host");
        Check(host.Kind == RelayConsoleCommandKind.Host && host.Port == 0, "host without port keeps the configured port");
        Check(Parse("/oc2r host 1024").Port == 1024 && Parse("/oc2r host 65535").Port == 65535, "host accepts boundary ports 1024 and 65535");
        Check(Parse("/oc2r host 24820").Port == 24820, "host accepts requested local port");
        RelayConsoleCommand hostLow = Parse("/oc2r host 1023");
        RelayConsoleCommand hostHigh = Parse("/oc2r host 65536");
        RelayConsoleCommand hostExtra = Parse("/oc2r host 24820 other");
        Check(hostLow.Port == 0 && !string.IsNullOrEmpty(hostLow.Error) && hostHigh.Port == 0 && !string.IsNullOrEmpty(hostHigh.Error)
              && hostExtra.Port == 0 && !string.IsNullOrEmpty(hostExtra.Error), "host rejects out-of-range or malformed ports without changing port");
        RelayConsoleCommand test = Parse("/oc2r test");
        Check(test.Kind == RelayConsoleCommandKind.Test && test.Seconds == 0, "test without seconds uses configured duration");
        Check(Parse("/oc2r test 10").Seconds == 10 && Parse("/oc2r test 600").Seconds == 600, "test accepts boundary durations 10 and 600 seconds");
        RelayConsoleCommand testShort = Parse("/oc2r test 9");
        RelayConsoleCommand testLong = Parse("/oc2r test 601");
        RelayConsoleCommand testText = Parse("/oc2r test 30x");
        RelayConsoleCommand testNegative = Parse("/oc2r test -30");
        Check(testShort.Kind == RelayConsoleCommandKind.Unknown && !string.IsNullOrEmpty(testShort.Error)
              && testLong.Kind == RelayConsoleCommandKind.Unknown && testText.Kind == RelayConsoleCommandKind.Unknown
              && testNegative.Kind == RelayConsoleCommandKind.Unknown,
            "test rejects durations outside 10–600 or malformed values");
    }

    private static void EndpointValidation()
    {
        Check(RelayEndpointText.TryParse("relay.example.com:23456", out string h, out int p) && h == "relay.example.com" && p == 23456, "DNS-name endpoint parses");
        Check(RelayEndpointText.TryParse("127.0.0.1:1", out h, out p) && h == "127.0.0.1" && p == 1, "IPv4 endpoint parses");
        Check(RelayEndpointText.TryParse("[2001:db8::1]:65535", out h, out p) && h == "2001:db8::1" && p == 65535, "bracketed IPv6 endpoint parses");
        Check(!RelayEndpointText.TryParse("host:0", out _, out _) && !RelayEndpointText.TryParse("host:65536", out _, out _), "endpoint rejects ports outside 1–65535");
        Check(!RelayEndpointText.TryParse("host", out _, out _) && !RelayEndpointText.TryParse("host:abc", out _, out _), "endpoint rejects missing or non-numeric port");
        Check(!RelayEndpointText.TryParse(":23456", out _, out _) && !RelayEndpointText.TryParse("bad host:23456", out _, out _)
              && !RelayEndpointText.TryParse("http://host:23456", out _, out _), "endpoint rejects missing host, embedded whitespace or URI slash");
        Check(!RelayEndpointText.TryParse(null, out _, out _), "endpoint rejects null");
    }
}
