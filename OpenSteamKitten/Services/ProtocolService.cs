using Microsoft.Win32;
using System;
using System.IO;

namespace OpenSteamKitten.Services
{
    public static class ProtocolService
    {
        public const string Scheme = "yutu-steamtools";

        public static bool IsSupportedScheme(string scheme)
            => scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase);

        public static void EnsureRegistered()
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    return;

                using var root = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + Scheme, writable: true);
                if (root == null)
                    return;

                root.SetValue("", "URL:yutu-steamtools Protocol", RegistryValueKind.String);
                root.SetValue("URL Protocol", "", RegistryValueKind.String);

                using (var icon = root.CreateSubKey("DefaultIcon", writable: true))
                {
                    icon?.SetValue("", $"\"{exePath}\",0", RegistryValueKind.String);
                }

                using (var command = root.CreateSubKey(@"shell\open\command", writable: true))
                {
                    command?.SetValue("", $"\"{exePath}\" \"%1\"", RegistryValueKind.String);
                }
            }
            catch
            {
                // Protocol registration is a convenience feature; app startup should not fail if registry is locked.
            }
        }
    }
}
