using System;
using System.Collections.Generic;
using System.Globalization;

namespace ValheimAdminAccess
{
    // UI hint for a client without a server-side authority channel. The caller supplies
    // a valid platform identity and a list received from this session's server.
    internal static class AdminIdentity
    {
        internal static bool Contains(ICollection<string> entries, string authenticatedId, bool steamBackend)
        {
            if (entries == null || entries.Count == 0 || string.IsNullOrEmpty(authenticatedId)) return false;
            const string steam = "Steam_";
            string bare = string.Empty;
            if (steamBackend && authenticatedId.StartsWith(steam, StringComparison.Ordinal))
            {
                if (authenticatedId.Length != steam.Length + 17) return false;
                bare = authenticatedId.Substring(steam.Length);
                // Public individual Steam account, desktop instance, non-zero account number.
                const ulong first = 76561197960265728UL;
                if (!ulong.TryParse(bare, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
                    id <= first || id > first + uint.MaxValue) return false;
            }
            string display = bare.Length == 0 ? string.Empty : "V_" + bare;
            foreach (string entry in entries)
            {
                if (entry == authenticatedId || (bare.Length != 0 && (entry == bare || entry == display)))
                    return true;
            }
            return false;
        }
    }
}
