using System;
using System.Text.RegularExpressions;

namespace DeepSeekHarnessLauncher
{
    internal static class ServicePageUrl
    {
        internal static bool IsUsable(string value, int port)
        {
            if (String.IsNullOrEmpty(value) || value.Length > 4096
                || !Regex.IsMatch(value, @"\Ahttps?://(?:127\.0\.0\.1|localhost|\[::1\])(?::[0-9]{1,5})?/?(?:\?token=[A-Za-z0-9._~-]+={0,2})?\z",
                    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)
                || !Uri.TryCreate(value, UriKind.Absolute, out Uri url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                || !url.IsLoopback || url.Port != port || port < 1 || url.UserInfo.Length != 0
                || (url.Query.Length > 0 && !url.Query.StartsWith("?token=", StringComparison.Ordinal)))
                return false;

            return true;
        }

        internal static bool TryReadAnnouncement(string line, int port, out string address)
        {
            address = null;
            if (String.IsNullOrEmpty(line) || line.Length > 8192) return false;
            string text = Regex.Replace(line, @"\x1b\[[0-9;]*m", "").Trim();
            const string prefix = "dsh web:";
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            string candidate = text.Substring(prefix.Length).Trim();
            if (!IsUsable(candidate, port)) return false;
            address = new Uri(candidate).AbsoluteUri;
            return true;
        }

        internal static string StripToken(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                || !url.IsLoopback || url.UserInfo.Length != 0)
                return value;

            var builder = new UriBuilder(url)
            {
                Path = "/",
                Query = String.Empty,
                Fragment = String.Empty
            };
            return builder.Uri.AbsoluteUri;
        }
    }
}
