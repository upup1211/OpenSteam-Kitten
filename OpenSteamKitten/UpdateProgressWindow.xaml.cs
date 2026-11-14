using System;
using System.Windows;

namespace OpenSteamKitten
{
    public partial class UpdateProgressWindow : Window
    {
        public UpdateProgressWindow()
        {
            InitializeComponent();
            SetProgress(-1);
        }

        public void SetProgress(double value)
        {
            if (double.IsNaN(value) || value < 0)
            {
                UpdateProgressBar.IsIndeterminate = true;
                PercentText.Text = "";
                StatusText.Text = "正在下载更新包...";
                return;
            }

            double clamped = Math.Clamp(value, 0, 1);
            double percent = clamped * 100;

            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = percent;
            PercentText.Text = $"{percent:0}%";

            StatusText.Text = clamped switch
            {
                < 0.85 => "正在下载更新包...",
                < 0.95 => "正在校验更新包...",
                _ => "正在应用更新..."
            };
        }
    }
}
