using System;

namespace DeepSeekHarnessLauncher
{
    internal static class ServicePageUrl
    {
        internal static bool IsUsable(string value, int port)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                || !url.IsLoopback || url.Port != port || url.UserInfo.Length != 0)
                return false;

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
