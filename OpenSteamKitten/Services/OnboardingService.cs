using Microsoft.Win32;

namespace OpenSteamKitten.Services
{
    public static class OnboardingService
    {
        private const string SettingsKeyPath = @"Software\YutuSteamTools";
        private const string GuideSeenValueName = "GuideSeen";

        public static bool ShouldShowGuide()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(SettingsKeyPath);
                object? value = key?.GetValue(GuideSeenValueName, 0);
                return Convert.ToInt32(value ?? 0) != 1;
            }
            catch
            {
                return true;
            }
        }

        public static void MarkGuideSeen()
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath, writable: true);
                key?.SetValue(GuideSeenValueName, 1, RegistryValueKind.DWord);
            }
            catch { }
        }
    }
}
