using System;
using System.Text.RegularExpressions;

namespace WLVPN.Utils
{
    internal static class DomainUtility
    {
        private static readonly Regex DomainRegex = new Regex(
            @"^(([a-zA-Z]{1})|([0-9]{1})|([a-zA-Z]{1}[a-zA-Z]{1})|([a-zA-Z]{1}[0-9]{1})|([0-9]{1}[a-zA-Z]{1})|([a-zA-Z0-9][\.a-zA-Z0-9-_]{1,61}[a-zA-Z0-9]))\.([a-zA-Z]{2,13}|[a-zA-Z0-9-]{2,30}\.[a-zA-Z]{2,3})$",
            RegexOptions.Compiled);

        /// <summary>
        /// Accepts a bare domain or an http/https URL and returns just the host, lower-cased.
        /// Syntax check only, no DNS lookup, so a domain that does not resolve today is still accepted.
        /// </summary>
        public static bool IsValidDomain(string input, out string domain)
        {
            domain = string.Empty;
            input = input?.Trim();
            if (string.IsNullOrEmpty(input))
            {
                return false;
            }

            if (Uri.TryCreate(input, UriKind.Absolute, out var uri))
            {
                if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                {
                    return false;
                }

                input = uri.Host;
            }

            if (!DomainRegex.IsMatch(input))
            {
                return false;
            }

            domain = input.ToLowerInvariant();
            return true;
        }
    }
}
