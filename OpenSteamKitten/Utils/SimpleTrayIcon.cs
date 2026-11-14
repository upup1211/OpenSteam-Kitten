using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;

namespace OpenSteamKitten.Utils
{
    /// <summary>
    /// 简单的系统托盘图标封装
    /// </summary>
    public class SimpleTrayIcon : IDisposable
    {
        private NotifyIcon? _notifyIcon;

        public SimpleTrayIcon(string text, Action onDoubleClick, Action onExit)
        {
            _notifyIcon = new NotifyIcon
            {
                Text = text,
                Visible = true,
                Icon = CreateYutuIcon()
            };

            _notifyIcon.DoubleClick += (s, e) => onDoubleClick?.Invoke();

            var contextMenu = new ContextMenuStrip();
            contextMenu.Items.Add("退出", null, (s, e) => onExit?.Invoke());
            _notifyIcon.ContextMenuStrip = contextMenu;
        }

        private Icon CreateYutuIcon()
        {
            string assetPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "branding", "yutu-steam-app.png");

            using Bitmap bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;

                using (SolidBrush brush = new SolidBrush(Color.FromArgb(7, 17, 30)))
                    g.FillEllipse(brush, 1, 1, 30, 30);

                if (File.Exists(assetPath))
                {
                    using Image source = Image.FromFile(assetPath);
                    g.DrawImage(source, 2, 2, 28, 28);
                }
                else
                {
                    using Pen pen = new Pen(Color.FromArgb(33, 208, 122), 2);
                    g.DrawEllipse(pen, 5, 5, 22, 22);
                    g.DrawLine(pen, 12, 10, 11, 3);
                    g.DrawLine(pen, 20, 10, 21, 3);
                }
            }

            IntPtr hIcon = bitmap.GetHicon();
            try
            {
                using Icon icon = Icon.FromHandle(hIcon);
                return (Icon)icon.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        /// <summary>
        /// 追加一个可勾选的菜单项（插在"退出"前面）。状态由外部回调决定，
        /// 封装在此处避免调用方（MainWindow）引入 WinForms 依赖。
        /// </summary>
        public void AddCheckableItem(string text, Func<bool> getCurrent, Action<bool> onToggle)
        {
            var menu = _notifyIcon?.ContextMenuStrip;
            if (menu == null) return;

            var item = new ToolStripMenuItem(text);
            // 菜单打开时从真相源同步勾选状态
            menu.Opening += (s, e) => item.Checked = getCurrent();
            // 点击翻转状态并通知调用方
            item.Click += (s, e) =>
            {
                item.Checked = !item.Checked;
                onToggle(item.Checked);
            };
            // 插在"退出"前面 → [勾选项, 退出]
            menu.Items.Insert(0, item);
        }

        /// <summary>
        /// 追加一个动态文案菜单项（文案在每次打开时刷新，点击触发回调）。插在"退出"前面。
        /// </summary>
        public void AddDynamicItem(Func<string> getText, Action onClick)
        {
            var menu = _notifyIcon?.ContextMenuStrip;
            if (menu == null) return;

            var item = new ToolStripMenuItem();
            menu.Opening += (s, e) => item.Text = getText();
            item.Click += (s, e) => onClick();
            menu.Items.Insert(0, item);
        }

        public void ShowNotification(string title, string text, bool warning = false)
        {
            _notifyIcon?.ShowBalloonTip(
                4000,
                title,
                text,
                warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        public void Dispose()
        {
            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
