using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace OpenSteamKitten
{
    public enum YutuDialogKind
    {
        Info,
        Success,
        Warning,
        Error,
        Question
    }

    public partial class YutuDialogWindow : Window
    {
        private readonly bool _showSecondary;

        private YutuDialogWindow(
            string title,
            string message,
            string primaryText,
            string secondaryText,
            bool showSecondary,
            YutuDialogKind kind)
        {
            InitializeComponent();

            _showSecondary = showSecondary;
            TitleText.Text = title;
            MessageText.Text = message;
            PrimaryButton.Content = primaryText;
            SecondaryButton.Content = secondaryText;
            SecondaryButton.Visibility = showSecondary ? Visibility.Visible : Visibility.Collapsed;

            ApplyKind(kind);
        }

        public static bool ShowConfirm(
            Window? owner,
            string title,
            string message,
            string primaryText = "确认",
            string secondaryText = "取消",
            YutuDialogKind kind = YutuDialogKind.Question)
        {
            var dialog = Create(owner, title, message, primaryText, secondaryText, true, kind);
            return dialog.ShowDialog() == true;
        }

        public static void ShowMessage(
            Window? owner,
            string title,
            string message,
            string primaryText = "知道了",
            YutuDialogKind kind = YutuDialogKind.Info)
        {
            var dialog = Create(owner, title, message, primaryText, string.Empty, false, kind);
            dialog.ShowDialog();
        }

        private static YutuDialogWindow Create(
            Window? owner,
            string title,
            string message,
            string primaryText,
            string secondaryText,
            bool showSecondary,
            YutuDialogKind kind)
        {
            var dialog = new YutuDialogWindow(title, message, primaryText, secondaryText, showSecondary, kind);
            if (owner != null)
            {
                dialog.Owner = owner;
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                dialog.Topmost = owner.Topmost;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            return dialog;
        }

        private void ApplyKind(YutuDialogKind kind)
        {
            switch (kind)
            {
                case YutuDialogKind.Success:
                    SubtitleText.Text = "操作已完成";
                    IconText.Text = "✓";
                    IconBorder.Background = Solid("#FF22C55E");
                    IconText.Foreground = Solid("#FF052E16");
                    break;

                case YutuDialogKind.Warning:
                    SubtitleText.Text = "需要确认";
                    IconText.Text = "!";
                    IconBorder.Background = Solid("#FFFBBF24");
                    IconText.Foreground = Solid("#FF422006");
                    break;

                case YutuDialogKind.Error:
                    SubtitleText.Text = "操作未完成";
                    IconText.Text = "×";
                    IconBorder.Background = Solid("#FFEF4444");
                    IconText.Foreground = Solid("#FFFFFFFF");
                    PrimaryButton.Background = Solid("#FFEF4444");
                    PrimaryButton.Foreground = Solid("#FFFFFFFF");
                    break;

                case YutuDialogKind.Question:
                    SubtitleText.Text = "等待确认";
                    IconText.Text = "?";
                    IconBorder.Background = Solid("#FF38BDF8");
                    IconText.Foreground = Solid("#FF082F49");
                    break;

                default:
                    SubtitleText.Text = "玉兔 SteamTools";
                    IconText.Text = "兔";
                    IconBorder.Background = Solid("#FF22C55E");
                    IconText.Foreground = Solid("#FF052E16");
                    break;
            }
        }

        private static SolidColorBrush Solid(string color)
        {
            return new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        }

        private void Primary_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }

        private void Secondary_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = _showSecondary ? false : true;
            Close();
        }

        private void Dialog_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape)
            {
                DialogResult = _showSecondary ? false : true;
                Close();
            }
        }
    }
}
