using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace OpenSteamKitten
{
    public static class YutuMessageBox
    {
        public static MessageBoxResult Show(string messageBoxText)
        {
            return Show(null, messageBoxText, "玉兔 SteamTools", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public static MessageBoxResult Show(string messageBoxText, string caption)
        {
            return Show(null, messageBoxText, caption, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button)
        {
            return Show(null, messageBoxText, caption, button, MessageBoxImage.Information);
        }

        public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            return Show(null, messageBoxText, caption, button, icon);
        }

        public static MessageBoxResult Show(Window owner, string messageBoxText, string caption)
        {
            return Show(owner, messageBoxText, caption, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public static MessageBoxResult Show(Window? owner, string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.Invoke(
                    () => Show(owner, messageBoxText, caption, button, icon),
                    DispatcherPriority.Normal);
            }

            if (button == MessageBoxButton.YesNoCancel)
            {
                return System.Windows.MessageBox.Show(owner, messageBoxText, caption, button, icon);
            }

            var resolvedOwner = ResolveOwner(owner);
            var kind = MapKind(icon, button);

            switch (button)
            {
                case MessageBoxButton.YesNo:
                    return YutuDialogWindow.ShowConfirm(
                        resolvedOwner,
                        caption,
                        messageBoxText,
                        "是",
                        "否",
                        kind) ? MessageBoxResult.Yes : MessageBoxResult.No;

                case MessageBoxButton.OKCancel:
                    return YutuDialogWindow.ShowConfirm(
                        resolvedOwner,
                        caption,
                        messageBoxText,
                        "确定",
                        "取消",
                        kind) ? MessageBoxResult.OK : MessageBoxResult.Cancel;

                default:
                    YutuDialogWindow.ShowMessage(
                        resolvedOwner,
                        caption,
                        messageBoxText,
                        "知道了",
                        kind);
                    return MessageBoxResult.OK;
            }
        }

        private static Window? ResolveOwner(Window? owner)
        {
            if (owner != null)
                return owner;

            var app = System.Windows.Application.Current;
            if (app == null)
                return null;

            return app.Windows
                .OfType<Window>()
                .FirstOrDefault(window => window.IsActive)
                ?? app.MainWindow;
        }

        private static YutuDialogKind MapKind(MessageBoxImage icon, MessageBoxButton button)
        {
            if (button == MessageBoxButton.YesNo || button == MessageBoxButton.OKCancel)
                return YutuDialogKind.Question;

            if (icon == MessageBoxImage.Error || icon == MessageBoxImage.Hand || icon == MessageBoxImage.Stop)
                return YutuDialogKind.Error;

            if (icon == MessageBoxImage.Warning || icon == MessageBoxImage.Exclamation)
                return YutuDialogKind.Warning;

            if (icon == MessageBoxImage.Question)
                return YutuDialogKind.Question;

            return YutuDialogKind.Info;
        }
    }
}
