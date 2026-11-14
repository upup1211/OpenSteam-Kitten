using OpenSteamKitten.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OpenSteamKitten
{
    public partial class LuaEntryManagerWindow : Window
    {
        private readonly LuaFileService _luaFileService;
        private readonly ProcessService _processService;
        private readonly ObservableCollection<LuaEntryRow> _entries = new();
        private readonly CancellationTokenSource _lookupCts = new();
        private static readonly HttpClient CoverHttp = new() { Timeout = TimeSpan.FromSeconds(6) };
        internal static readonly BitmapImage CoverPlaceholder = CreateBitmapImage(
            new Uri("pack://siteoforigin:,,,/Resources/branding/yutu-steam-app.png"));
        private ICollectionView _entriesView = null!;
        private int _lookupGeneration;
        private bool _isResolvingSteamNames;
        private bool _hasLoaded;
        private bool _isInitialized;

        public LuaEntryManagerWindow(LuaFileService luaFileService, ProcessService processService)
        {
            InitializeComponent();
            _luaFileService = luaFileService;
            _processService = processService;
            _entriesView = CollectionViewSource.GetDefaultView(_entries);
            _entriesView.Filter = FilterEntry;
            _entriesView.SortDescriptions.Add(new SortDescription(nameof(LuaEntryRow.DisplayNameText), ListSortDirection.Ascending));
            CardsList.ItemsSource = _entriesView;
            EntriesList.ItemsSource = _entriesView;
            _isInitialized = true;
            UpdateSearchPlaceholder();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_hasLoaded) return;
            _hasLoaded = true;
            await LoadEntriesAsync();
        }

        private async Task LoadEntriesAsync()
        {
            int generation = ++_lookupGeneration;
            SummaryText.Text = "正在读取 Steam 入库清单...";
            IReadOnlyList<LuaEntry> sourceEntries;
            try
            {
                sourceEntries = await Task.Run(() => _luaFileService.ListLuaEntries());
            }
            catch (Exception ex)
            {
                SummaryText.Text = "读取入库清单失败";
                EmptyState.Visibility = Visibility.Visible;
                YutuDialogWindow.ShowMessage(this, "清单读取失败",
                    $"读取 Steam Lua 清单时发生错误：{ex.Message}\n\n请检查 Steam Lua 目录权限后重试。",
                    "知道了", YutuDialogKind.Warning);
                return;
            }
            if (generation != _lookupGeneration || _lookupCts.IsCancellationRequested) return;
            foreach (var entry in _entries)
                entry.PropertyChanged -= Entry_PropertyChanged;
            _entries.Clear();
            foreach (var entry in sourceEntries)
            {
                var row = new LuaEntryRow(entry);
                row.PropertyChanged += Entry_PropertyChanged;
                _entries.Add(row);
            }
            _entriesView.Refresh();
            UpdateState();
            _ = ResolveMissingNamesFromSteamAsync(generation);
            _ = LoadCoversAsync(generation);
        }

        private bool FilterEntry(object value)
        {
            if (value is not LuaEntryRow entry) return false;
            string query = SearchBox?.Text?.Trim() ?? string.Empty;
            if (query.Length > 0 && !entry.DisplayNameText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !entry.AppIdText.Contains(query, StringComparison.OrdinalIgnoreCase)) return false;
            int filter = FilterCombo?.SelectedIndex ?? 0;
            return filter == 0 || (filter == 1 && entry.Entry.IsInstalledInSteam) || (filter == 2 && !entry.Entry.IsInstalledInSteam);
        }

        private void RefreshView()
        {
            if (!_isInitialized || _entriesView == null) return;
            _entriesView.Refresh();
        }

        private void UpdateSearchPlaceholder()
        {
            if (SearchPlaceholder == null || SearchBox == null) return;
            SearchPlaceholder.Visibility = string.IsNullOrWhiteSpace(SearchBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void UpdateState()
        {
            if (!_isInitialized || _entriesView == null || SummaryText == null || EmptyState == null) return;
            int total = _entries.Count;
            int visible = _entriesView.Cast<object>().Count();
            int selected = _entries.Count(entry => entry.IsSelected);
            int installed = _entries.Count(entry => entry.Entry.IsInstalledInSteam);
            SummaryText.Text = total == 0 ? "共 0 个游戏" : $"共 {total} 个游戏，Steam 已安装 {installed} 个";
            if (_isResolvingSteamNames) SummaryText.Text += "，正在补全名称...";
            SelectedCountText.Text = visible == total ? $"已选择 {selected} 个" : $"显示 {visible} / {total}，已选择 {selected} 个";
            DeleteSelectedButton.IsEnabled = selected > 0;
            EmptyState.Visibility = visible == 0 ? Visibility.Visible : Visibility.Collapsed;
            CardsScroll.Visibility = (visible == 0 || EntriesList.Visibility == Visibility.Visible) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void Entry_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LuaEntryRow.IsSelected)) UpdateState();
            if (e.PropertyName == nameof(LuaEntryRow.DisplayNameText)) { RefreshView(); UpdateState(); }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_isInitialized) return;
            UpdateSearchPlaceholder();
            RefreshView();
            UpdateState();
        }

        private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized) return;
            RefreshView();
            UpdateState();
        }

        private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized || _entriesView == null) return;
            _entriesView.SortDescriptions.Clear();
            switch (SortCombo.SelectedIndex)
            {
                case 1: _entriesView.SortDescriptions.Add(new SortDescription(nameof(LuaEntryRow.DisplayNameText), ListSortDirection.Descending)); break;
                case 2: _entriesView.SortDescriptions.Add(new SortDescription(nameof(LuaEntryRow.AppIdText), ListSortDirection.Ascending)); break;
                case 3: _entriesView.SortDescriptions.Add(new SortDescription(nameof(LuaEntryRow.LastWriteTime), ListSortDirection.Descending)); break;
                default: _entriesView.SortDescriptions.Add(new SortDescription(nameof(LuaEntryRow.DisplayNameText), ListSortDirection.Ascending)); break;
            }
            RefreshView();
        }

        private void ViewCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isInitialized) return;
            bool list = ViewCombo.SelectedIndex == 1;
            EntriesList.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
            CardsScroll.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
            UpdateState();
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (LuaEntryRow entry in _entriesView) entry.IsSelected = true;
            UpdateState();
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadEntriesAsync();

        private async void AddGame_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Lua 入库清单 (*.lua)|*.lua|所有文件 (*.*)|*.*",
                Multiselect = true,
                Title = "选择要添加的 Lua 入库清单"
            };
            if (dialog.ShowDialog(this) != true) return;
            int added = 0;
            foreach (string file in dialog.FileNames)
                if (await _luaFileService.AddLuaFileAsync(file)) added++;
            if (added > 0) await LoadEntriesAsync();
        }

        private void OpenLuaFolder_Click(object sender, RoutedEventArgs e) => _processService.OpenLuaDirectory();

        private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
        {
            var selected = _entries.Where(entry => entry.IsSelected).ToList();
            await DeleteRowsAsync(selected);
        }

        private async void CardMenu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button button || button.Tag is not LuaEntryRow row) return;
            var menu = new ContextMenu();
            var delete = new MenuItem { Header = "删除这个游戏", Tag = row };
            delete.Click += async (_, _) => await DeleteRowsAsync(new[] { row });
            var open = new MenuItem { Header = "打开 Lua 目录" };
            open.Click += (_, _) => _processService.OpenLuaDirectory();
            menu.Items.Add(delete);
            menu.Items.Add(open);
            menu.IsOpen = true;
        }

        private async Task DeleteRowsAsync(IReadOnlyCollection<LuaEntryRow> selected)
        {
            if (selected.Count == 0) return;
            bool confirmed = YutuDialogWindow.ShowConfirm(this, "确认删除入库清单",
                $"将删除选中的 {selected.Count} 个 Lua 入库清单。\n\n删除后需要重启 Steam 才会生效。",
                "删除", "取消", YutuDialogKind.Warning);
            if (!confirmed) return;

            int removed = 0;
            foreach (var row in selected)
                if (_luaFileService.DeleteLuaEntry(row.Entry, out _)) removed++;
            await LoadEntriesAsync();
            if (removed == 0) return;
            bool restart = YutuDialogWindow.ShowConfirm(this, "删除完成",
                $"已删除 {removed} 个入库清单。\n\n是否现在重启 Steam 让删除生效？",
                "重启 Steam", "稍后重启", YutuDialogKind.Success);
            if (restart) await _processService.RestartSteamAsync();
        }

        private async Task ResolveMissingNamesFromSteamAsync(int generation)
        {
            var missing = _entries.Where(entry => entry.NeedsSteamNameLookup).ToList();
            if (missing.Count == 0) return;
            _isResolvingSteamNames = true;
            UpdateState();
            try
            {
                foreach (var row in missing)
                {
                    if (generation != _lookupGeneration || _lookupCts.IsCancellationRequested) return;
                    string name = await _luaFileService.ResolveDisplayNameFromSteamAsync(row.Entry.AppId, _lookupCts.Token);
                    if (!string.IsNullOrWhiteSpace(name) && generation == _lookupGeneration) row.SetDisplayName(name);
                    await Task.Delay(80, _lookupCts.Token);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (generation == _lookupGeneration) { _isResolvingSteamNames = false; UpdateState(); }
            }
        }

        private void EntryCheckBox_Changed(object sender, RoutedEventArgs e) => UpdateState();
        private void Close_Click(object sender, RoutedEventArgs e) => Close();

        private void CoverImage_Failed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Image image)
                image.Source = CoverPlaceholder;
        }

        private async Task LoadCoversAsync(int generation)
        {
            var rows = _entries.Where(row => !string.IsNullOrWhiteSpace(row.CoverUrl)).ToList();
            await Parallel.ForEachAsync(rows,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = _lookupCts.Token },
                async (row, ct) =>
                {
                    var source = await GetCoverAsync(row.CoverUrl, row.Entry.AppId, ct);
                    if (source == null || generation != _lookupGeneration) return;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (generation == _lookupGeneration) row.SetCoverSource(source);
                    });
                });
        }

        private static async Task<BitmapImage?> GetCoverAsync(string url, string appId, CancellationToken ct)
        {
            try
            {
                string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YutuSteamTools", "covers");
                Directory.CreateDirectory(cacheDir);
                string cachePath = Path.Combine(cacheDir, $"{appId}.jpg");
                if (File.Exists(cachePath))
                {
                    try
                    {
                        byte[] cachedBytes = await File.ReadAllBytesAsync(cachePath, ct);
                        if (cachedBytes.Length >= 256)
                            return CreateBitmapImage(cachedBytes);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { }

                    try { File.Delete(cachePath); } catch { }
                }

                byte[]? bytes = await DownloadCoverBytesAsync(url, ct);
                if (bytes == null && !string.IsNullOrWhiteSpace(appId))
                {
                    string? apiCoverUrl = await ResolveSteamCoverUrlAsync(appId, ct);
                    if (!string.IsNullOrWhiteSpace(apiCoverUrl))
                        bytes = await DownloadCoverBytesAsync(apiCoverUrl, ct);
                }

                if (bytes == null || bytes.Length < 256) return null;
                try { await File.WriteAllBytesAsync(cachePath, bytes, ct); } catch { }
                return CreateBitmapImage(bytes);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch { return null; }
        }

        private static async Task<byte[]?> DownloadCoverBytesAsync(string url, CancellationToken ct)
        {
            try
            {
                using var response = await CoverHttp.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) return null;
                byte[] bytes = await response.Content.ReadAsByteArrayAsync(ct);
                return bytes.Length >= 256 ? bytes : null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<string?> ResolveSteamCoverUrlAsync(string appId, CancellationToken ct)
        {
            try
            {
                string apiUrl = $"https://store.steampowered.com/api/appdetails?appids={Uri.EscapeDataString(appId)}&filters=basic&l=schinese";
                using var response = await CoverHttp.GetAsync(apiUrl, ct);
                if (!response.IsSuccessStatusCode) return null;

                string json = await response.Content.ReadAsStringAsync(ct);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty(appId, out JsonElement appElement) ||
                    !appElement.TryGetProperty("success", out JsonElement successElement) ||
                    successElement.ValueKind != JsonValueKind.True ||
                    !appElement.TryGetProperty("data", out JsonElement dataElement))
                    return null;

                if (dataElement.TryGetProperty("header_image", out JsonElement headerElement))
                {
                    string? header = headerElement.GetString();
                    if (!string.IsNullOrWhiteSpace(header)) return header;
                }

                if (dataElement.TryGetProperty("capsule_image", out JsonElement capsuleElement))
                {
                    string? capsule = capsuleElement.GetString();
                    if (!string.IsNullOrWhiteSpace(capsule)) return capsule;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 封面仅是辅助信息，接口失败时保留占位图。
            }

            return null;
        }

        private static BitmapImage CreateBitmapImage(Uri uri)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = uri;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }

        private static BitmapImage CreateBitmapImage(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }

        protected override void OnClosed(EventArgs e)
        {
            _lookupCts.Cancel();
            _lookupCts.Dispose();
            base.OnClosed(e);
        }
    }

    public sealed class LuaEntryRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string _displayName;
        private ImageSource _coverSource = null!;
        public LuaEntryRow(LuaEntry entry) { Entry = entry; _displayName = entry.DisplayName; _coverSource = LuaEntryManagerWindow.CoverPlaceholder; }
        public event PropertyChangedEventHandler? PropertyChanged;
        public LuaEntry Entry { get; }
        public bool IsSelected { get => _isSelected; set { if (_isSelected == value) return; _isSelected = value; OnPropertyChanged(nameof(IsSelected)); } }
        public string AppIdText => string.IsNullOrWhiteSpace(Entry.AppId) ? "未识别" : Entry.AppId;
        public string AppIdLine => string.IsNullOrWhiteSpace(Entry.AppId) ? Entry.FileName : $"AppID: {Entry.AppId}";
        public string DisplayNameText => string.IsNullOrWhiteSpace(_displayName) ? (!string.IsNullOrWhiteSpace(Entry.AppId) ? $"AppID {Entry.AppId}" : Entry.FileName) : _displayName;
        public string FileName => Entry.FileName;
        public DateTime LastWriteTime => Entry.LastWriteTime;
        public string LastWriteText => Entry.LastWriteTime.ToString("yyyy-MM-dd HH:mm");
        public string InstallStatusText => string.IsNullOrWhiteSpace(Entry.AppId) ? "状态未知" : (Entry.IsInstalledInSteam ? "已安装" : "未安装");
        public string CoverUrl => int.TryParse(Entry.AppId, out int appId) && appId > 0 ? $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/header.jpg" : "pack://siteoforigin:,,,/Resources/branding/yutu-steam-app.png";
        public ImageSource CoverSource => _coverSource;
        public bool HasRealDisplayName => !string.IsNullOrWhiteSpace(_displayName);
        public bool NeedsSteamNameLookup => !string.IsNullOrWhiteSpace(Entry.AppId) && !HasRealDisplayName;
        public void SetDisplayName(string displayName)
        {
            string value = (displayName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(value) || value.Equals(_displayName, StringComparison.Ordinal)) return;
            _displayName = value;
            OnPropertyChanged(nameof(DisplayNameText));
            OnPropertyChanged(nameof(HasRealDisplayName));
            OnPropertyChanged(nameof(NeedsSteamNameLookup));
        }
        public void SetCoverSource(ImageSource source)
        {
            _coverSource = source;
            OnPropertyChanged(nameof(CoverSource));
        }
        private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
