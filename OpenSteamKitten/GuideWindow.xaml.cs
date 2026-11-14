using System.Windows;

namespace OpenSteamKitten
{
    public partial class GuideWindow : Window
    {
        public GuideWindow(bool showRememberOption)
        {
            InitializeComponent();

            DoNotShowAgainCheckBox.Visibility = showRememberOption
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        public bool DoNotShowAgain => DoNotShowAgainCheckBox.IsChecked == true;

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
            Close();
        }
    }
}
