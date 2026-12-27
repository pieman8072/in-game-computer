using System;
using System.Net;
using System.Net.Sockets;

namespace IngameComputer.Browser
{
    /// <summary>
    /// Address rules shared by the server, the client and the tests: what a typed address becomes, which addresses a
    /// screen may load at all, and which ones point into the player's own network.
    ///
    /// Every check is made on the <see cref="Canonical"/> form of an address and that same form is what Chromium is
    /// given, so the two can never read one address in two different ways (a look-alike host, a hidden "user@" part,
    /// full-width digits that turn into 127.0.0.1...). No Vintage Story references.
    /// </summary>
    public static class UrlRules
    {
        /// <summary>Longest address that is typed, saved with the world and shared with other players.</summary>
        public const int MaxLength = 2048;
        /// <summary>Longest address a page may go to by itself or through a link (sign-in pages use very long ones).
        /// Above <see cref="MaxLength"/> it stays on the player's own screen.</summary>
        public const int MaxLinkLength = 60000;

        // ------------------------------------------------------------------ canonical form

        /// <summary>
        /// The one spelling of a web address that is checked and loaded: lower-case http/https scheme, the host in plain
        /// ASCII (international names as punycode, number tricks like 0x7f.1 or 2130706433 as 127.0.0.1), no "user@"
        /// part, the port only if it isn't the usual one, then path, query and fragment percent-encoded.
        /// Null for anything that isn't a well-formed http or https address, or is longer than <paramref name="maxLength"/>.
        /// </summary>
        public static string Canonical(string url, int maxLength = MaxLength)
        {
            if (!Parse(url, maxLength, out Uri u, out string host)) return null;
            string s = SiteOf(u, host) + u.PathAndQuery + u.Fragment;
            return s.Length > maxLength ? null : s;
        }

        /// <summary>Only the site of a web address ("https://example.com:8443/"), or null if it isn't one.</summary>
        public static string Site(string url) => Parse(url, MaxLinkLength, out Uri u, out string host) ? SiteOf(u, host) + "/" : null;

        private static string SiteOf(Uri u, string host) => u.Scheme + "://" + host + (u.IsDefaultPort ? "" : ":" + u.Port);

        /// <summary>
        /// Parses an http/https address the strict way. <paramref name="host"/> is the ASCII host as it goes into the
        /// canonical address (IPv6 in brackets).
        /// </summary>
        private static bool Parse(string url, int maxLength, out Uri u, out string host)
        {
            u = null;
            host = null;
            if (string.IsNullOrEmpty(url) || url.Length > maxLength) return false;
            foreach (char c in url) if (c < 0x20 || c == 0x7f) return false;       // tabs, line breaks, NUL...
            if (!Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
            if (u.Port < 1 || u.Port > 65535) return false;

            try
            {
                if (u.HostNameType == UriHostNameType.IPv6)
                {
                    string text = u.IdnHost;
                    int zone = text.IndexOf('%');
                    if (zone >= 0) text = text.Substring(0, zone);                  // no zone ids in web addresses
                    if (!IPAddress.TryParse(text, out IPAddress v6) || v6.AddressFamily != AddressFamily.InterNetworkV6) return false;
                    host = "[" + v6 + "]";
                    return true;
                }

                // IdnHost maps international and look-alike characters the way browsers do (full-width letters and
                // digits, ideographic full stops...), so a full-width "youtube.com" or "127.0.0.1" shows what it is.
                string ascii = (u.IdnHost ?? "").ToLowerInvariant();
                if (!IsPlainHost(ascii)) return false;

                // A name whose last part is a number is an IP address to a browser, whatever it looked like before
                // mapping: read it again so it ends up as a normal dotted address, or refuse it.
                if (u.HostNameType != UriHostNameType.IPv4 && EndsInNumber(ascii))
                {
                    if (!Uri.TryCreate("http://" + ascii.TrimEnd('.') + "/", UriKind.Absolute, out Uri again)
                        || again.HostNameType != UriHostNameType.IPv4) return false;
                    ascii = again.Host;
                }
                else if (u.HostNameType == UriHostNameType.IPv4) ascii = u.Host;
                host = ascii;
                return true;
            }
            catch (Exception)
            {
                return false; // a host the IDN mapping refuses
            }
        }

        /// <summary>Letters, digits, '-', '_' and dots only, no empty parts (one trailing dot is allowed).</summary>
        private static bool IsPlainHost(string host)
        {
            if (host.Length == 0 || host.Length > 253) return false;
            int label = 0;
            for (int i = 0; i < host.Length; i++)
            {
                char c = host[i];
                if (c == '.')
                {
                    if (label == 0) return false;                                   // ".." or a leading dot
                    label = 0;
                    continue;
                }
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
                if (!ok || ++label > 63) return false;
            }
            return true;
        }

        /// <summary>Is the last part of the host a number (decimal, or 0x hex)? Browsers then read the host as IPv4.</summary>
        private static bool EndsInNumber(string host)
        {
            string h = host.TrimEnd('.');
            string last = h.Substring(h.LastIndexOf('.') + 1);
            if (last.Length == 0) return false;
            if (last.StartsWith("0x"))
            {
                for (int i = 2; i < last.Length; i++) if (!Uri.IsHexDigit(last[i])) return false;
                return true;
            }
            foreach (char c in last) if (c < '0' || c > '9') return false;
            return true;
        }

        // ------------------------------------------------------------------ what may be loaded

        /// <summary>
        /// Turn address-bar text into an address: adds https:// to bare addresses, turns other text into a search.
        /// Returns null for things a shared screen must never open (file:, javascript:, chrome:, data: ...).
        /// </summary>
        public static string Normalize(string input, string searchUrl = "https://duckduckgo.com/?q=")
        {
            if (input == null) return null;
            string s = input.Trim();
            if (s.Length == 0) return null;
            if (s.Length > MaxLength) return null;
            string lower = s.ToLowerInvariant();
            if (lower.StartsWith("http://") || lower.StartsWith("https://")) return Canonical(s);
            if (lower == "about:blank") return "about:blank";
            int colon = lower.IndexOf(':');
            int slash = lower.IndexOf('/');
            if (colon > 0 && (slash < 0 || colon < slash))
            {
                // "localhost:8080" or "example.com:443/x" are host:port. Schemes a screen must never open are refused;
                // any other text with a colon in it ("site:reddit.com news", "error: file not found") is a search.
                bool hostPort = int.TryParse(lower.Substring(colon + 1).Split('/')[0], out _);
                if (!hostPort) return IsRefusedScheme(lower, colon) ? null : Canonical(searchUrl + Uri.EscapeDataString(s));
            }
            bool looksLikeHost = !s.Contains(' ') && (s.Contains('.') || lower.StartsWith("localhost"));
            if (looksLikeHost) return Canonical("https://" + s);
            return Canonical(searchUrl + Uri.EscapeDataString(s));
        }

        private static readonly string[] RefusedSchemes =
        {
            "javascript", "vbscript", "data", "file", "blob", "filesystem", "about", "view-source", "devtools",
            "chrome", "chrome-extension", "chrome-untrusted", "chrome-search",
        };

        /// <summary>Is the text before the colon a scheme to refuse, or the whole thing something that must not go to a
        /// search site (a path, or a login or mail address)?</summary>
        private static bool IsRefusedScheme(string lower, int colon)
        {
            char next = colon + 1 < lower.Length ? lower[colon + 1] : ' ';
            if (next == '/' || next == '\\') return true;
            if (lower.Contains('@') && !lower.Contains(' ')) return true;
            return Array.IndexOf(RefusedSchemes, lower.Substring(0, colon).Trim()) >= 0;
        }

        /// <summary>
        /// An address the server sent, as this player's browser may load it: the canonical web address or
        /// "about:blank". Null for everything else (other schemes, broken addresses). The client checks every address
        /// with this itself; it never relies on the server having done so.
        /// </summary>
        public static string Loadable(string url)
        {
            if (url == "about:blank") return url;
            return Canonical(url);
        }

        /// <summary>
        /// Schemes the browser engine may navigate to at all, whoever asks: web pages, our own notice pages (data:),
        /// blank pages and pages a site built itself (blob:). Everything else (file:, chrome:, devtools:, links that
        /// start other programs...) is refused inside the browser, below every other rule.
        /// </summary>
        public static bool IsBrowsable(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return true;
            if (url.Equals("about:blank", StringComparison.OrdinalIgnoreCase) || url.StartsWith("about:blank#", StringComparison.OrdinalIgnoreCase)
                || url.Equals("about:srcdoc", StringComparison.OrdinalIgnoreCase)) return true;
            if (url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return Parse(url.Substring(5), MaxLinkLength, out _, out _);
            return Parse(url, MaxLinkLength, out _, out _);
        }

        // ------------------------------------------------------------------ hosts

        /// <summary>
        /// Host of a web address for comparing and showing: ASCII, lower case, no trailing dot, IPv6 in brackets.
        /// "" if the address isn't a well-formed http/https address.
        /// </summary>
        public static string Host(string url)
        {
            return Parse(url, MaxLinkLength, out _, out string host) ? host.TrimEnd('.') : "";
        }

        /// <summary>A host someone typed into a list ("YouTube.com", "https://www.example.com/x") in the form <see cref="Host"/> gives.</summary>
        public static string HostEntry(string entry)
        {
            string e = (entry ?? "").Trim();
            if (e.Length == 0) return "";
            return Host(e.Contains("://") ? e : "https://" + e);
        }

        /// <summary>
        /// Does this address point into the player's own PC or network (localhost, 192.168.x.x, a router's name...)?
        /// Such addresses only load when the player asked for them: a page someone else picks must not reach the
        /// player's router, NAS or local programs. Addresses that aren't well-formed count as local too.
        /// </summary>
        public static bool IsLocalAddress(string url)
        {
            if (url == "about:blank") return false;
            return !Parse(url, MaxLinkLength, out _, out string host) || IsLocalHost(host);
        }

        /// <summary>Is the host written as an IP address (so there is no name to look up)?</summary>
        public static bool IsIpAddress(string url) => IPAddress.TryParse(Host(url).Trim('[', ']'), out _);

        /// <summary>The same site, give or take "www." in front.</summary>
        public static bool SameSite(string a, string b)
        {
            string x = Host(a), y = Host(b);
            if (x.StartsWith("www.")) x = x.Substring(4);
            if (y.StartsWith("www.")) y = y.Substring(4);
            return x.Length > 0 && x == y;
        }

        /// <summary>
        /// For a frame inside a page (the address as Chromium gives it, already in its own plain spelling): is it a
        /// web address on the player's own PC or network? Unlike <see cref="IsLocalAddress"/>, everything that isn't an
        /// http/https address is simply "no": frames show data:, blob: and about: documents and very long addresses
        /// all the time, and those are no reason to refuse one.
        /// </summary>
        public static bool IsLocalWebAddress(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            int start;
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) start = 7;
            else if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) start = 8;
            else return false;
            int end = url.IndexOfAny(new[] { '/', '?', '#', '\\' }, start);
            string authority = end < 0 ? url.Substring(start) : url.Substring(start, end - start);
            int at = authority.LastIndexOf('@');
            if (at >= 0) authority = authority.Substring(at + 1);
            string host;
            if (authority.StartsWith("["))
            {
                int close = authority.IndexOf(']');
                if (close < 0) return true;                                         // broken: not something to let through
                host = authority.Substring(0, close + 1);
            }
            else
            {
                int port = authority.LastIndexOf(':');
                host = port >= 0 ? authority.Substring(0, port) : authority;
            }
            return IsLocalHost(host);
        }

        private static readonly string[] LocalSuffixes =
        {
            "localhost", "local", "localdomain", "lan", "home", "internal", "intranet", "corp", "private", "home.arpa",
            // Names home routers answer to.
            "fritz.box", "easy.box", "speedport.ip", "routerlogin.net", "routerlogin.com", "tplinkwifi.net",
            "tplinkmodem.net", "tplinkrepeater.net", "asusrouter.com", "router.asus.com", "mywifiext.net", "dlinkrouter.local",
        };

        /// <summary><paramref name="host"/> as <see cref="Host"/> returns it.</summary>
        public static bool IsLocalHost(string host)
        {
            string h = (host ?? "").TrimEnd('.').ToLowerInvariant();
            if (h.Length == 0) return true;
            if (h[0] == '[') return !IPAddress.TryParse(h.Trim('[', ']'), out IPAddress v6) || IsLocalIp(v6);
            if (IPAddress.TryParse(h, out IPAddress ip) && ip.AddressFamily == AddressFamily.InterNetwork) return IsLocalIp(ip);
            if (!h.Contains('.')) return true;                                      // "router", "nas", "localhost"
            foreach (string s in LocalSuffixes)
                if (h == s || h.EndsWith("." + s)) return true;
            return false;
        }

        /// <summary>Loopback, private, link-local, carrier-NAT, multicast and other addresses that aren't the public internet.</summary>
        public static bool IsLocalIp(IPAddress ip)
        {
            if (ip == null) return true;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv4MappedToIPv6) return IsLocalIp(ip.MapToIPv4());
                byte[] b = ip.GetAddressBytes();
                bool first96Zero = true;
                for (int i = 0; i < 12; i++) if (b[i] != 0) { first96Zero = false; break; }
                if (first96Zero) return true;                                       // ::, ::1 and the old ::a.b.c.d form
                if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b)   // 64:ff9b::/96 (NAT64) carries an IPv4 address
                    return IsLocalIp(new IPAddress(new[] { b[12], b[13], b[14], b[15] }));
                if (b[0] == 0x20 && b[1] == 0x02)                                   // 2002::/16 (6to4) carries one too
                    return IsLocalIp(new IPAddress(new[] { b[2], b[3], b[4], b[5] }));
                if ((b[0] & 0xfe) == 0xfc) return true;                             // fc00::/7 unique local
                if (b[0] == 0xfe && (b[1] & 0x80) == 0x80) return true;             // fe80::/10 link-local, fec0::/10 site-local
                if (b[0] == 0xff) return true;                                      // multicast
                return false;
            }
            if (ip.AddressFamily != AddressFamily.InterNetwork) return true;
            byte[] a = ip.GetAddressBytes();
            if (a[0] == 0 || a[0] == 10 || a[0] == 127) return true;                // "this" network, private, loopback
            if (a[0] == 100 && (a[1] & 0xc0) == 64) return true;                    // 100.64.0.0/10 carrier NAT / VPN meshes
            if (a[0] == 169 && a[1] == 254) return true;                            // link-local (also cloud metadata)
            if (a[0] == 172 && (a[1] & 0xf0) == 16) return true;                    // 172.16.0.0/12
            if (a[0] == 192 && a[1] == 168) return true;
            if (a[0] == 192 && a[1] == 0 && a[2] == 0) return true;                 // 192.0.0.0/24
            if (a[0] == 198 && (a[1] & 0xfe) == 18) return true;                    // 198.18.0.0/15 test networks
            if (a[0] >= 224) return true;                                           // multicast, reserved, broadcast
            return false;
        }

        // ------------------------------------------------------------------ short links

        /// <summary>Link shorteners: the address doesn't show where the link really goes.</summary>
        public static readonly string[] LinkShorteners =
        {
            "bit.ly", "bitly.com", "tinyurl.com", "t.co", "goo.gl", "ow.ly", "is.gd", "v.gd", "buff.ly", "rebrand.ly",
            "cutt.ly", "shorturl.at", "tiny.cc", "rb.gy", "bl.ink", "s.id", "t.ly", "lnkd.in", "shorte.st", "adf.ly",
            "qrco.de", "tr.im", "short.io", "shorturl.com", "soo.gd", "clck.ru", "u.to", "x.co", "y2u.be", "shorturl.gg",
            "lnk.to", "trib.al", "dlvr.it", "rebrandly.com", "bitly.ws", "1url.com", "tny.im", "chilp.it",
        };

        public static bool IsLinkShortener(string url)
        {
            string h = Host(url);
            if (h.StartsWith("www.")) h = h.Substring(4);
            foreach (string s in LinkShorteners)
                if (h == s || h.EndsWith("." + s)) return true;
            return false;
        }
    }
}
