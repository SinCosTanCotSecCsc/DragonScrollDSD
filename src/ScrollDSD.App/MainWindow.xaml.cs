using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using ScrollDSD.Core.Dictionaries;
using ScrollDSD.Core.Dsd;
using ScrollDSD.Core.Mcm;
using ScrollDSD.Core.Models;
using ScrollDSD.Core.Nexus;
using ScrollDSD.Core.Pipeline;
using ScrollDSD.Core.Plugin;
using ScrollDSD.Core.Termbase;
using ScrollDSD.Core.Translation;
using ScrollDSD.Core.Util;

namespace ScrollDSD.App;

public enum ToastKind { Info, Success, Warning, Error }

internal sealed class SavedModContext
{
    public string Text { get; set; } = string.Empty;
    public string AutoText { get; set; } = string.Empty;
    public bool IsManual { get; set; }
    public bool Enabled { get; set; } = true;
    public string NexusUrl { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; }
}

public partial class MainWindow : Window
{
    private enum RunMode { Fresh, Running, Continue, Completed }

    private enum StepState { Idle, Active, Done, Warning, Error }

    private readonly AppSettings _settings;
    private readonly TermbaseService _termbase;
    private readonly TranslationMemoryService _translationMemory;
    private readonly LlmClient _llmClient;
    private readonly LocalizationPipeline _pipeline;
    private readonly DispatcherTimer _toastTimer;
    private readonly TextBlock[] _stepDetails;
    private readonly Border[] _stepBorders;
    private readonly Border[] _stepCircles;
    private readonly TextBlock[] _stepGlyphs;
    private readonly TextBlock[] _stepTitles;
    private readonly StepState[] _stepStates = new StepState[4];

    private List<TranslationItem> _items = new();
    private ListCollectionView _itemsView;
    private PluginInfo? _plugin;
    private string? _pluginPath;
    private string? _loadedPluginPath;
    private McmTranslationFile? _mcmFile;
    private List<string> _extractionWarnings = new();
    private CancellationTokenSource? _cts;
    private bool _isRunning;
    private RunMode _runMode = RunMode.Fresh;
    private bool _needsReexport;
    private ExportResult? _lastExport;
    private PipelineRunResult? _lastResult;

    private string _filter = "all";
    private string _search = string.Empty;
    private TranslationItem? _selectedItem;
    private bool _ready;
    private bool _detailLoading;

    private string _uiProvider = "Ollama";
    private string _editOllamaUrl = "http://127.0.0.1:11434";
    private string _editOpenAiUrl = "http://127.0.0.1:1234";
    private bool _loadingSettings;
    private bool _termImportTouched;
    private List<string> _modelList = new();

    private Dictionary<string, SavedModContext> _savedModContexts = new(StringComparer.OrdinalIgnoreCase);
    private string _modContextText = string.Empty;
    private string _modContextAutoText = string.Empty;
    private string _modContextSourceSummary = string.Empty;
    private bool _modContextEnabled = true;
    private bool _modContextIsManual;
    private string _modContextNexusUrl = string.Empty;
    private string _overlayNexusUrl = string.Empty;
    private string _overlaySourceSummary = string.Empty;
    private bool _contextOverlayLoading;
    private bool _overlayUseAuto = true;

    private bool _isImportingDictionaries;
    private bool _isDeletingTermbase;
    private NexusModPage? _nexusPage;
    private bool _nexusBusy;
    private bool _nexusDirty;
    private bool _nexusLoadingUi;

    public MainWindow()
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        if (Height > workArea.Height - 10) Height = Math.Max(MinHeight, workArea.Height - 10);
        if (Width > workArea.Width - 10) Width = Math.Max(MinWidth, workArea.Width - 10);
        _settings = LoadSettingsFromDisk();
        _termbase = new TermbaseService();
        _translationMemory = new TranslationMemoryService();
        _translationMemory.Load();
        if (!string.IsNullOrEmpty(_translationMemory.LoadError))
            Dispatcher.BeginInvoke(() => ShowToast(_translationMemory.LoadError!, ToastKind.Warning));
        _llmClient = new LlmClient();
        _pipeline = new LocalizationPipeline(_llmClient, _translationMemory);

        _stepBorders = new[] { Step0, Step1, Step2, Step3 };
        _stepCircles = new[] { Step0Circle, Step1Circle, Step2Circle, Step3Circle };
        _stepGlyphs = new[] { Step0Glyph, Step1Glyph, Step2Glyph, Step3Glyph };
        _stepTitles = new[] { Step0Title, Step1Title, Step2Title, Step3Title };
        _stepDetails = new[] { Step0Detail, Step1Detail, Step2Detail, Step3Detail };

        _toastTimer = new DispatcherTimer();
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastBorder.Visibility = Visibility.Collapsed; };

        _itemsView = new ListCollectionView(_items) { Filter = FilterItem };
        ResultsGrid.ItemsSource = _itemsView;

        _termbase.Load();
        LoadSavedModContexts();
        PopulateGuideTypes();
        ResetStepsIdle();
        LoadSettingsIntoUi();
        RefreshTermbaseUi();
        RefreshConfigStrip();
        _ready = true;
        UpdateActionButtons();
        RunStatusText.Text = "等待选择插件";
    }

    // =====================================================================
    // Settings
    // =====================================================================
    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static AppSettings LoadSettingsFromDisk()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8), SettingsJson);
                if (loaded != null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.OllamaBaseUrl)) loaded.OllamaBaseUrl = "http://127.0.0.1:11434";
                    if (string.IsNullOrWhiteSpace(loaded.OpenAiBaseUrl)) loaded.OpenAiBaseUrl = "http://127.0.0.1:1234";
                    if (string.IsNullOrWhiteSpace(loaded.OutputDirectory)) loaded.OutputDirectory = AppPaths.DefaultOutputDirectory;
                    loaded.BatchSize = Math.Clamp(loaded.BatchSize, 1, 30);
                    loaded.TimeoutSeconds = Math.Clamp(loaded.TimeoutSeconds, 10, 1800);
                    if (loaded.Provider is not ("Ollama" or "OpenAI")) loaded.Provider = "Ollama";
                    return loaded;
                }
            }
        }
        catch { /* fall back to defaults */ }
        return new AppSettings();
    }

    private void SaveSettingsToDisk()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var temp = AppPaths.SettingsFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_settings, SettingsJson), new UTF8Encoding(false));
            File.Move(temp, AppPaths.SettingsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            ShowToast("设置保存失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void LoadSettingsIntoUi()
    {
        _loadingSettings = true;
        _uiProvider = _settings.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? "OpenAI" : "Ollama";
        _editOllamaUrl = _settings.OllamaBaseUrl;
        _editOpenAiUrl = _settings.OpenAiBaseUrl;
        ProviderOllamaRadio.IsChecked = _uiProvider == "Ollama";
        ProviderOpenAiRadio.IsChecked = _uiProvider == "OpenAI";
        BaseUrlBox.Text = _uiProvider == "Ollama" ? _editOllamaUrl : _editOpenAiUrl;
        UpdateBaseUrlHint();
        ModelBox.Text = _settings.Model;
        ApiKeyBox.Password = _settings.ApiKey ?? string.Empty;
        TemperatureSlider.Value = Math.Clamp(_settings.Temperature * 100, 0, 150);
        TemperatureValueText.Text = (TemperatureSlider.Value / 100).ToString("0.00", CultureInfo.InvariantCulture);
        BatchSizeBox.Text = _settings.BatchSize.ToString(CultureInfo.InvariantCulture);
        TimeoutBox.Text = _settings.TimeoutSeconds.ToString(CultureInfo.InvariantCulture);
        ExtraPromptBox.Text = _settings.ExtraSystemPrompt ?? string.Empty;
        OutputDirBox.Text = _settings.OutputDirectory;
        Mo2DirBox.Text = _settings.Mo2ModsDirectory ?? string.Empty;
        AutoExportCheck.IsChecked = _settings.AutoExport;
        StrictTokensCheck.IsChecked = _settings.StrictTokens;
        NexusApiKeyBox.Password = _settings.NexusApiKey ?? string.Empty;
        NexusProxyCheck.IsChecked = _settings.NexusUseSystemProxy;
        _loadingSettings = false;
    }

    private void UpdateBaseUrlHint()
    {
        BaseUrlHintText.Text = _uiProvider == "OpenAI"
            ? "OpenAI 兼容服务：自动拼接 /v1/chat/completions；若地址以 /v1 结尾则直接拼接 /chat/completions。"
            : "Ollama 原生接口：填写服务根地址（默认 http://127.0.0.1:11434），软件会自动拼接 /api/chat。";
    }

    private AppSettings CollectSettingsFromUi()
    {
        var provider = ProviderOpenAiRadio.IsChecked == true ? "OpenAI" : "Ollama";
        var url = (BaseUrlBox.Text ?? string.Empty).Trim();
        if (url.Length > 0 && !url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        if (provider == "Ollama") _editOllamaUrl = url; else _editOpenAiUrl = url;

        var updated = new AppSettings
        {
            Version = _settings.Version,
            Provider = provider,
            OllamaBaseUrl = string.IsNullOrWhiteSpace(_editOllamaUrl) ? "http://127.0.0.1:11434" : _editOllamaUrl.Trim(),
            OpenAiBaseUrl = string.IsNullOrWhiteSpace(_editOpenAiUrl) ? "http://127.0.0.1:1234" : _editOpenAiUrl.Trim(),
            Model = (ModelBox.Text ?? string.Empty).Trim(),
            ApiKey = ApiKeyBox.Password ?? string.Empty,
            Temperature = Math.Round(TemperatureSlider.Value / 100.0, 2),
            ExtraSystemPrompt = (ExtraPromptBox.Text ?? string.Empty).Trim(),
            OutputDirectory = (OutputDirBox.Text ?? string.Empty).Trim(),
            Mo2ModsDirectory = (Mo2DirBox.Text ?? string.Empty).Trim(),
            AutoExport = AutoExportCheck.IsChecked == true,
            StrictTokens = StrictTokensCheck.IsChecked == true,
            NexusApiKey = NexusApiKeyBox.Password ?? string.Empty,
            NexusUseSystemProxy = NexusProxyCheck.IsChecked == true,
            LastPluginPath = _pluginPath ?? _settings.LastPluginPath,
        };
        if (!int.TryParse(BatchSizeBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var batch) || batch < 1 || batch > 30)
            throw new ArgumentException("每批条数必须是 1–30 之间的整数。");
        if (!int.TryParse(TimeoutBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout) || timeout < 10 || timeout > 1800)
            throw new ArgumentException("请求超时必须是 10–1800 之间的整数（秒）。");
        updated.BatchSize = batch;
        updated.TimeoutSeconds = timeout;

        var activeUrl = updated.ActiveBaseUrl;
        if (string.IsNullOrWhiteSpace(activeUrl) || !Uri.TryCreate(activeUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("服务地址无效，请填写形如 http://127.0.0.1:11434 的地址。");
        if (string.IsNullOrWhiteSpace(updated.OutputDirectory))
            throw new ArgumentException("输出目录不能为空。");
        if (updated.Mo2ModsDirectory.Length > 0 && !Directory.Exists(updated.Mo2ModsDirectory))
            throw new ArgumentException("MO2 mods 目录不存在，请重新选择或留空。");
        return updated;
    }

    private LlmOptions ReadLlmOptionsFromUi()
    {
        var provider = ProviderOpenAiRadio.IsChecked == true ? "OpenAI" : "Ollama";
        var url = (BaseUrlBox.Text ?? string.Empty).Trim();
        var temp = Math.Round(TemperatureSlider.Value / 100.0, 2);
        var batch = int.TryParse(BatchSizeBox.Text, out var b) ? Math.Clamp(b, 1, 30) : 8;
        var timeout = int.TryParse(TimeoutBox.Text, out var t) ? Math.Clamp(t, 10, 1800) : 180;
        return new LlmOptions
        {
            Provider = provider,
            BaseUrl = provider == "OpenAI"
                ? (url.Length == 0 ? _settings.OpenAiBaseUrl : url)
                : (url.Length == 0 ? _settings.OllamaBaseUrl : url),
            Model = (ModelBox.Text ?? string.Empty).Trim(),
            ApiKey = ApiKeyBox.Password ?? string.Empty,
            Temperature = temp,
            BatchSize = batch,
            TimeoutSeconds = timeout,
            ExtraSystemPrompt = (ExtraPromptBox.Text ?? string.Empty).Trim(),
        };
    }

    private void Provider_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings || !_ready || sender is not RadioButton rb || rb.IsChecked != true) return;
        var next = rb.Tag as string == "OpenAI" ? "OpenAI" : "Ollama";
        if (next == _uiProvider) return;
        if (_uiProvider == "OpenAI") _editOpenAiUrl = BaseUrlBox.Text.Trim(); else _editOllamaUrl = BaseUrlBox.Text.Trim();
        _uiProvider = next;
        BaseUrlBox.Text = next == "OpenAI" ? _editOpenAiUrl : _editOllamaUrl;
        UpdateBaseUrlHint();
    }

    private void TemperatureSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TemperatureValueText == null) return;
        TemperatureValueText.Text = (TemperatureSlider.Value / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var updated = CollectSettingsFromUi();
            updated.LastPluginPath = _pluginPath ?? _settings.LastPluginPath;
            CopyInto(updated, _settings);
            SaveSettingsToDisk();
            LoadSettingsIntoUi();
            RefreshConfigStrip();
            ShowToast(string.IsNullOrWhiteSpace(_settings.Model) ? "设置已保存。提示：尚未填写模型名称，未命中词典的文本将无法翻译。" : "设置已保存。", string.IsNullOrWhiteSpace(_settings.Model) ? ToastKind.Warning : ToastKind.Success);
        }
        catch (ArgumentException ex)
        {
            ShowToast(ex.Message, ToastKind.Warning);
        }
    }

    private static void CopyInto(AppSettings src, AppSettings dst)
    {
        dst.Version = src.Version; dst.Provider = src.Provider; dst.OllamaBaseUrl = src.OllamaBaseUrl; dst.OpenAiBaseUrl = src.OpenAiBaseUrl;
        dst.Model = src.Model; dst.ApiKey = src.ApiKey; dst.Temperature = src.Temperature; dst.BatchSize = src.BatchSize; dst.TimeoutSeconds = src.TimeoutSeconds;
        dst.ExtraSystemPrompt = src.ExtraSystemPrompt; dst.OutputDirectory = src.OutputDirectory; dst.Mo2ModsDirectory = src.Mo2ModsDirectory;
        dst.AutoExport = src.AutoExport; dst.StrictTokens = src.StrictTokens; dst.LastPluginPath = src.LastPluginPath;
        dst.NexusApiKey = src.NexusApiKey; dst.NexusUseSystemProxy = src.NexusUseSystemProxy;
    }

    private void ResetSettings_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定将所有设置恢复为默认值吗？\n（包括模型、输出目录、MO2 目录与严格校验选项；术语库不受影响）", "恢复默认设置", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _loadingSettings = true;
        _uiProvider = "Ollama";
        _editOllamaUrl = "http://127.0.0.1:11434";
        _editOpenAiUrl = "http://127.0.0.1:1234";
        ProviderOllamaRadio.IsChecked = true;
        BaseUrlBox.Text = _editOllamaUrl;
        UpdateBaseUrlHint();
        ModelBox.Text = "qwen2.5:7b";
        ApiKeyBox.Password = string.Empty;
        TemperatureSlider.Value = 20;
        BatchSizeBox.Text = "8";
        TimeoutBox.Text = "180";
        ExtraPromptBox.Text = string.Empty;
        OutputDirBox.Text = AppPaths.DefaultOutputDirectory;
        Mo2DirBox.Text = string.Empty;
        AutoExportCheck.IsChecked = true;
        StrictTokensCheck.IsChecked = true;
        NexusApiKeyBox.Password = string.Empty;
        NexusProxyCheck.IsChecked = true;
        _loadingSettings = false;
        ShowToast("已填入默认值，点击「保存设置」后生效。", ToastKind.Info);
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        TestConnectionButton.IsEnabled = false;
        LlmTestStatusText.Foreground = BrushHelper.Get("GoldSoft");
        LlmTestStatusText.Text = "正在测试连接与模型响应…";
        try
        {
            var options = ReadLlmOptionsFromUi();
            var message = await _llmClient.TestConnectionAsync(options, CancellationToken.None);
            LlmTestStatusText.Foreground = BrushHelper.Get("Success");
            LlmTestStatusText.Text = message;
            ShowToast("连接测试成功", ToastKind.Success);
        }
        catch (LlmException ex)
        {
            LlmTestStatusText.Foreground = BrushHelper.Get("Danger");
            LlmTestStatusText.Text = ex.Message;
            ShowToast("连接测试失败", ToastKind.Error);
        }
        catch (Exception ex)
        {
            LlmTestStatusText.Foreground = BrushHelper.Get("Danger");
            LlmTestStatusText.Text = "测试失败：" + ex.Message;
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    private async void RefreshModels_Click(object sender, RoutedEventArgs e)
    {
        RefreshModelsButton.IsEnabled = false;
        var oldText = LlmTestStatusText.Text;
        LlmTestStatusText.Foreground = BrushHelper.Get("GoldSoft");
        LlmTestStatusText.Text = "正在获取模型列表…";
        try
        {
            var models = await _llmClient.ListModelsAsync(ReadLlmOptionsFromUi(), CancellationToken.None);
            _modelList = models;
            if (models.Count == 0)
            {
                LlmTestStatusText.Foreground = BrushHelper.Get("Warning");
                LlmTestStatusText.Text = "服务已连接，但没有返回可用模型。请确认已下载/加载模型。";
                ShowToast("没有获取到模型列表，请检查服务是否已加载模型。", ToastKind.Warning);
                return;
            }
            ModelsListBox.ItemsSource = models;
            ModelsPopup.IsOpen = true;
            LlmTestStatusText.Foreground = BrushHelper.Get("Success");
            LlmTestStatusText.Text = $"连接成功，发现 {models.Count} 个模型。请在上方列表选择。";
            if (ModelsPopup.Child is FrameworkElement fe) fe.MinWidth = Math.Max(320, ModelBox.ActualWidth);
        }
        catch (LlmException ex)
        {
            LlmTestStatusText.Foreground = BrushHelper.Get("Danger");
            LlmTestStatusText.Text = ex.Message;
            ShowToast("刷新模型列表失败", ToastKind.Error);
        }
        finally
        {
            RefreshModelsButton.IsEnabled = true;
        }
    }

    private void ModelsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ModelsListBox.SelectedItem is string model && !string.IsNullOrWhiteSpace(model))
        {
            ModelBox.Text = model;
            ModelsPopup.IsOpen = false;
            ShowToast("已选择模型：" + model, ToastKind.Info);
        }
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择汉化输出目录" };
        if (Directory.Exists(OutputDirBox.Text)) dialog.InitialDirectory = OutputDirBox.Text;
        if (dialog.ShowDialog(this) == true) OutputDirBox.Text = dialog.FolderName;
    }

    private void BrowseMo2_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 MO2 的 mods 目录" };
        if (Directory.Exists(Mo2DirBox.Text)) dialog.InitialDirectory = Mo2DirBox.Text;
        else if (Directory.Exists(OutputDirBox.Text)) dialog.InitialDirectory = OutputDirBox.Text;
        if (dialog.ShowDialog(this) == true) Mo2DirBox.Text = dialog.FolderName;
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e) => OpenInExplorer(AppPaths.DataDirectory);

    private void OpenNexusApiKeyPage_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://www.nexusmods.com/settings/api-keys") { UseShellExecute = true }); }
        catch (Exception ex) { ShowToast("无法打开浏览器：" + ex.Message, ToastKind.Error); }
    }

    private void UpdateTermbaseDeleteButtons()
    {
        if (!_ready) return;
        var canDelete = !_isRunning && !_isImportingDictionaries && !_isDeletingTermbase && !_termbase.IsEmpty;
        if (TermbaseDeleteButton != null) TermbaseDeleteButton.IsEnabled = canDelete;
        if (ClearTermbaseButton != null) ClearTermbaseButton.IsEnabled = canDelete;
    }

    /// <summary>One-click delete of the whole termbase (imported dictionaries + manual terms); used by the glossary page and settings page buttons.</summary>
    private async void ClearTermbase_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，暂时不能删除术语库。", ToastKind.Warning); return; }
        if (_isImportingDictionaries) { ShowToast("正在导入词典，请等待导入完成后再删除术语库。", ToastKind.Warning); return; }
        if (_isDeletingTermbase) return;
        if (_termbase.IsEmpty) { ShowToast("当前没有可删除的术语库。", ToastKind.Info); return; }
        if (MessageBox.Show("确定一键删除已有术语库吗？\n\n将删除全部已导入的词典来源、词条与手动术语，且无法恢复。\n（不会删除已导出的汉化 Mod、模组背景与程序设置。）", "一键删除术语库", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        _isDeletingTermbase = true;
        UpdateTermbaseDeleteButtons();
        try
        {
            await _termbase.ClearAsync();
            _termImportTouched = false;
            RefreshTermbaseUi();
            MarkTermbaseChanged();
            ShowToast("已有术语库已删除，可以重新导入词典。", ToastKind.Info);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowToast("删除术语库失败：" + ex.Message, ToastKind.Error);
        }
        finally
        {
            _isDeletingTermbase = false;
            UpdateTermbaseDeleteButtons();
        }
    }

    // =====================================================================
    // Navigation / window chrome
    // =====================================================================
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton rb) return;
        if (rb == NavWorkbench) ShowPage(0);
        else if (rb == NavGlossary) ShowPage(1);
        else if (rb == NavNexus) ShowPage(2);
        else if (rb == NavSettings) ShowPage(3);
        else if (rb == NavGuide) ShowPage(4);
    }

    private void ShowPage(int index)
    {
        PageWorkbench.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageGlossary.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageNexus.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        PageGuide.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        if (index == 1) RefreshTermbaseUi();
        else if (index == 2) UpdateNexusButtons();
        else if (index == 3) { ModelsPopup.IsOpen = false; LoadSettingsIntoUi(); }
    }

    private void GoGlossary_Click(object sender, RoutedEventArgs e) => NavGlossary.IsChecked = true;
    private void GoSettings_Click(object sender, RoutedEventArgs e) => NavSettings.IsChecked = true;

    private void MinButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaxButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (MaxButtonGlyph == null) return;
        var max = WindowState == WindowState.Maximized;
        MaxButtonGlyph.Text = max ? "\uE923" : "\uE922";
        MaxButton.ToolTip = max ? "还原" : "最大化";
        RootFrame.Margin = max ? new Thickness(7) : new Thickness(0);
        RootFrame.BorderThickness = max ? new Thickness(0) : new Thickness(1);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (ModContextOverlay.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape) { ModContextOverlay.Visibility = Visibility.Collapsed; e.Handled = true; }
            return;
        }
        if (e.Key == Key.F5 && StartButton.IsEnabled) { StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); e.Handled = true; }
        else if (e.Key == Key.Escape && _isRunning) { CancelCurrent(); e.Handled = true; }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_termbase.LoadError)) ShowToast(_termbase.LoadError!, ToastKind.Warning);
        if (!string.IsNullOrEmpty(_settings.LastPluginPath) && File.Exists(_settings.LastPluginPath) &&
            Path.GetExtension(_settings.LastPluginPath).ToLowerInvariant() is ".esp" or ".esm" or ".esl")
        {
            SelectPlugin(_settings.LastPluginPath);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_isRunning)
        {
            if (MessageBox.Show("汉化任务仍在进行中，确定要退出吗？\n已完成的翻译不会保存。", "退出龙语译坊", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            try { _cts?.Cancel(); } catch { }
        }
        if (_ready)
        {
            _settings.LastPluginPath = _pluginPath ?? _settings.LastPluginPath;
            if (!_isRunning)
            {
                try
                {
                    var current = CollectSettingsFromUi();
                    // Only remember the plugin path; unsaved form edits are not silently applied.
                    _settings.LastPluginPath = current.LastPluginPath;
                }
                catch { }
            }
            SaveSettingsToDisk();
        }
        _llmClient.Dispose();
    }

    // =====================================================================
    // Toast
    // =====================================================================
    public void ShowToast(string message, ToastKind kind = ToastKind.Info)
    {
        var (bg, border, icon, fg, seconds) = kind switch
        {
            ToastKind.Success => ("#16271F", "#2B5642", "\uE73E", "Success", 4.0),
            ToastKind.Warning => ("#2C2213", "#5A4526", "\uE7BA", "Warning", 4.8),
            ToastKind.Error => ("#2D191B", "#5B2A2D", "\uE783", "Danger", 5.8),
            _ => ("#1E2834", "#33495F", "\uE946", "Info", 4.0),
        };
        ToastBorder.Background = BrushFromHex(bg);
        ToastBorder.BorderBrush = BrushFromHex(border);
        ToastIcon.Text = icon;
        ToastIcon.Foreground = BrushHelper.Get(fg);
        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Start();
    }

    private static SolidColorBrush BrushFromHex(string hex) => (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;

    // =====================================================================
    // Plugin selection
    // =====================================================================
    private void BrowsePlugin_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，请等待完成或先取消。", ToastKind.Warning); return; }
        var dialog = new OpenFileDialog
        {
            Title = "选择 Skyrim 插件",
            Filter = "Skyrim 插件 (*.esp;*.esm;*.esl)|*.esp;*.esm;*.esl|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrEmpty(_pluginPath) && Directory.Exists(Path.GetDirectoryName(_pluginPath))) dialog.InitialDirectory = Path.GetDirectoryName(_pluginPath);
        if (dialog.ShowDialog(this) == true) SelectPlugin(dialog.FileName);
    }

    private string[] GetDroppedPaths(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return Array.Empty<string>();
        return e.Data.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(f => !string.IsNullOrWhiteSpace(f)).ToArray()
            : Array.Empty<string>();
    }

    private void ShowDragOverlay(string glyph, string title, string detail)
    {
        DragDropGlyph.Text = glyph;
        DragDropTitle.Text = title;
        DragDropDetail.Text = detail;
        DragDropOverlay.Visibility = Visibility.Visible;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        if (_isRunning || ModContextOverlay.Visibility == Visibility.Visible)
        {
            DragDropOverlay.Visibility = Visibility.Collapsed;
            return;
        }
        var paths = GetDroppedPaths(e);
        if (paths.Length == 0) { DragDropOverlay.Visibility = Visibility.Collapsed; return; }
        e.Effects = DragDropEffects.Copy;
        var onGlossary = PageGlossary.Visibility == Visibility.Visible;
        if (onGlossary)
        {
            ShowDragOverlay("\uE838", "松开鼠标导入词典", "文件夹会递归导入其中全部词典；支持同时拖入多个文件 / 文件夹。");
            return;
        }
        var firstPlugin = paths.FirstOrDefault(DictionaryFolderScanner.IsPluginFile);
        if (firstPlugin != null)
        {
            var extra = paths.Length > 1 ? "，其余文件 / 文件夹将作为词典导入。" : " · 将选择为当前插件。";
            ShowDragOverlay("\uE8E5", "松开鼠标选择插件", Path.GetFileName(firstPlugin) + extra);
        }
        else
        {
            ShowDragOverlay("\uE838", "松开鼠标导入词典", "将打开术语库并导入拖入的文件 / 文件夹（文件夹递归读取其中全部词典）。");
        }
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        // PreviewDragLeave tunnels through child elements while the pointer is still inside the window;
        // only hide the overlay when the pointer really left the window bounds.
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
            DragDropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Window_PreviewDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        DragDropOverlay.Visibility = Visibility.Collapsed;
        if (_isRunning)
        {
            ShowToast("正在汉化，暂时不能选择插件或修改术语库。", ToastKind.Warning);
            return;
        }
        if (ModContextOverlay.Visibility == Visibility.Visible) return;
        var paths = GetDroppedPaths(e);
        if (paths.Length == 0) return;

        var onGlossary = PageGlossary.Visibility == Visibility.Visible;
        if (onGlossary)
        {
            var pluginFiles = paths.Where(DictionaryFolderScanner.IsPluginFile).ToArray();
            var dictionaryPaths = paths.Where(p => !DictionaryFolderScanner.IsPluginFile(p)).ToArray();
            if (pluginFiles.Length > 0)
                ShowToast("插件文件请在「汉化工作台」选择或拖入；已跳过 " + string.Join("、", pluginFiles.Select(Path.GetFileName)) + "。", ToastKind.Warning);
            if (dictionaryPaths.Length > 0) await ImportDictionaryPathsAsync(dictionaryPaths);
            return;
        }

        var firstPlugin = paths.FirstOrDefault(DictionaryFolderScanner.IsPluginFile);
        if (firstPlugin != null)
        {
            SelectPlugin(firstPlugin);
            var others = paths.Where(p => !string.Equals(p, firstPlugin, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (others.Length > 0)
            {
                NavGlossary.IsChecked = true;
                await ImportDictionaryPathsAsync(others);
            }
            else
            {
                ShowToast("已选择插件：" + Path.GetFileName(firstPlugin), ToastKind.Info);
            }
            return;
        }

        NavGlossary.IsChecked = true;
        await ImportDictionaryPathsAsync(paths);
    }

    private void SelectPlugin(string path)
    {
        if (_isRunning) return;
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) { ShowToast("找不到文件：" + full, ToastKind.Warning); return; }
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is not (".esp" or ".esm" or ".esl")) { ShowToast("仅支持 .esp / .esm / .esl 插件文件。", ToastKind.Warning); return; }
        _pluginPath = full;
        _plugin = null;
        _loadedPluginPath = null;
        _mcmFile = null;
        try { _mcmFile = McmTranslationFile.Find(full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { _mcmFile = null; }
        _extractionWarnings.Clear();
        _runMode = RunMode.Fresh;
        _needsReexport = false;
        _lastExport = null;
        _lastResult = null;
        ClearItemsUi();
        ResetResultFilters();
        HideExportBanner();
        ResetStepsIdle();
        RunProgress.Value = 0;
        RunStatusText.Text = _mcmFile != null
            ? $"已选择插件，发现 MCM 翻译文件 {_mcmFile.FileName}（{_mcmFile.Entries.Count} 条），等待开始"
            : "已选择插件，等待开始";
        RefreshCountsUi();

        var probe = ProbePluginHeader(full);
        LoadModContextForPlugin(probe, full);
        PluginEmptyPanel.Visibility = Visibility.Collapsed;
        PluginSelectedPanel.Visibility = Visibility.Visible;
        BrowsePluginButton.Content = "更换插件";
        ClearPluginButton.Visibility = Visibility.Visible;
        ShowPluginCard(probe, extracted: false);
        if (_mcmFile != null && _mcmFile.Entries.Count > 0)
            ShowToast($"发现 MCM/Interface 翻译文件：{_mcmFile.FileName}（{_mcmFile.Entries.Count} 条），将一并翻译并导出。", ToastKind.Info);

        _settings.LastPluginPath = full;
        SaveSettingsToDisk();
        UpdateActionButtons();
    }

    private static PluginInfo ProbePluginHeader(string path)
    {
        var fi = new FileInfo(path);
        var ext = fi.Extension.ToLowerInvariant();
        var info = new PluginInfo
        {
            FilePath = fi.FullName, FileName = fi.Name, Stem = Path.GetFileNameWithoutExtension(fi.Name),
            FileSize = fi.Length, IsEsm = ext == ".esm", IsLight = ext == ".esl",
        };
        try
        {
            using var fs = File.OpenRead(path);
            var buffer = new byte[Math.Min(fi.Length, 256 * 1024)];
            var read = fs.Read(buffer, 0, buffer.Length);
            if (read >= 24 && Encoding.ASCII.GetString(buffer, 0, 4) == "TES4")
            {
                var flags = BitConverter.ToUInt32(buffer, 8);
                info.HeaderFlags = flags;
                info.IsEsm = info.IsEsm || (flags & 1) != 0;
                info.IsLight = info.IsLight || (flags & 0x200) != 0;
                info.IsLocalized = (flags & 0x80) != 0;
                var headerSize = BitConverter.ToUInt32(buffer, 4);
                var end = (int)Math.Min(read, 24L + headerSize);
                var pos = 24;
                while (pos + 6 <= end)
                {
                    var type = Encoding.ASCII.GetString(buffer, pos, 4);
                    var size = BitConverter.ToUInt16(buffer, pos + 4);
                    if (pos + 6 + size <= end)
                    {
                        if (type == "MAST")
                        {
                            info.Masters.Add(DecodeHeaderString(buffer, pos + 6, size));
                        }
                        else if (type == "CNAM")
                        {
                            info.Author = DecodeHeaderString(buffer, pos + 6, size);
                        }
                        else if (type == "SNAM")
                        {
                            info.Description = DecodeHeaderString(buffer, pos + 6, size);
                        }
                    }
                    pos += 6 + size;
                }
            }
        }
        catch { }
        return info;
    }

    private static string DecodeHeaderString(byte[] buffer, int start, int size)
    {
        var len = Array.IndexOf(buffer, (byte)0, start, size);
        if (len < 0) len = start + size;
        if (len <= start) return string.Empty;
        try { return new UTF8Encoding(false, true).GetString(buffer, start, len - start); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(buffer, start, len - start); }
    }

    private string? CurrentMemoryScope => string.IsNullOrWhiteSpace(_pluginPath) ? null : TranslationMemoryService.ScopeKey(_pluginPath);

    private int CurrentMemoryCount => CurrentMemoryScope is { Length: > 0 } scope ? _translationMemory.CountTerms(scope) : 0;

    private void UpdateMemoryButtons()
    {
        if (!_ready) return;
        if (ClearMemoryButton != null) ClearMemoryButton.IsEnabled = !_isRunning && !_isImportingDictionaries && _translationMemory.TotalTermCount > 0;
    }

    private void ClearMemory_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，请等待完成后再清空术语记忆。", ToastKind.Warning); return; }
        var total = _translationMemory.TotalTermCount;
        if (total == 0) { ShowToast("当前没有跨批次术语记忆。", ToastKind.Info); return; }
        var scopes = _translationMemory.TotalScopeCount;
        if (MessageBox.Show($"确定清空所有跨批次术语记忆吗？\n\n将删除 {scopes} 个插件共 {total} 条已记住的译名，之后翻译不再沿用这些译名。\n（不会影响和光词典、手动术语与已导出的汉化 Mod。）", "清空术语记忆", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            _translationMemory.ClearAll();
            if (_plugin != null) ShowPluginCard(_plugin, extracted: true);
            ShowToast("跨批次术语记忆已清空。", ToastKind.Info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast("清空术语记忆失败：" + ex.Message, ToastKind.Error);
        }
        UpdateMemoryButtons();
    }

    private void ShowPluginCard(PluginInfo p, bool extracted)
    {
        PluginNameText.Text = p.FileName;
        PluginPathText.Text = p.FilePath;
        PluginKindText.Text = p.KindBadge;
        PluginLocalizedBadge.Visibility = p.IsLocalized ? Visibility.Visible : Visibility.Collapsed;
        PluginLightBadge.Visibility = p.IsLight && p.KindBadge != "ESL" ? Visibility.Visible : Visibility.Collapsed;
        var mcm = _mcmFile;
        PluginMcmBadge.Visibility = mcm != null && mcm.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (mcm != null)
        {
            PluginMcmBadgeText.Text = mcm.Entries.Count > 0 ? $"MCM {mcm.Entries.Count}" : "MCM";
            PluginMcmBadge.ToolTip = $"已发现 MCM/Interface 翻译文件：\n{mcm.RelativePath}\n{mcm.Entries.Count} 条键值文本 · {mcm.EncodingName}\n翻译后会覆盖写回同名中文文件，随 Mod 一并导出。";
        }
        var mcmSummary = mcm != null && mcm.Entries.Count > 0 ? $" · MCM {mcm.Entries.Count} 条" : "";
        var memCount = CurrentMemoryCount;
        var memSummary = memCount > 0 ? $" · 术语记忆 {memCount} 条" : "";
        if (extracted)
        {
            var version = p.HeaderVersion > 0 ? $"v{p.HeaderVersion:0.00}" : "";
            var masters = p.Masters.Count == 0 ? "无主文件" : $"{p.Masters.Count} 个主文件";
            PluginMetaText.Text = $"{masters} · {p.RecordCount:N0} 条记录 · {TextUtil.FormatByteSize(p.FileSize)} {version} · SHA-256 {p.Sha256[..12]}…{mcmSummary}{memSummary}";
            PluginMetaText.ToolTip = $"归属插件：{p.FileName}\n主文件：{(p.Masters.Count == 0 ? "（无）" : string.Join("、", p.Masters))}\n头部版本：{p.HeaderVersion:0.00} · 标志：0x{p.HeaderFlags:X8}\nSHA-256：{p.Sha256}" + (string.IsNullOrEmpty(p.Author) ? "" : $"\n作者：{p.Author}") + (string.IsNullOrEmpty(p.Description) ? "" : $"\n描述：{p.Description}") + (mcm != null ? $"\nMCM 翻译：{mcm.RelativePath}（{mcm.Entries.Count} 条，{mcm.EncodingName}）" : "") + (memCount > 0 ? $"\n跨批次术语记忆：{memCount} 条（后续批次/重新运行会自动沿用，可在「模型与输出」中清空）" : "");
        }
        else
        {
            var masters = p.Masters.Count == 0 ? "无主文件" : $"{p.Masters.Count} 个主文件";
            PluginMetaText.Text = $"{masters} · {TextUtil.FormatByteSize(p.FileSize)} · 等待提取记录{mcmSummary}{memSummary}";
            var tip = p.Masters.Count > 0 ? "主文件：" + string.Join("、", p.Masters) : "";
            if (mcm != null) tip += (tip.Length > 0 ? "\n" : "") + $"MCM 翻译：{mcm.RelativePath}（{mcm.Entries.Count} 条，{mcm.EncodingName}）";
            if (memCount > 0) tip += (tip.Length > 0 ? "\n" : "") + $"跨批次术语记忆：{memCount} 条";
            PluginMetaText.ToolTip = tip.Length > 0 ? tip : null;
        }
    }

    private void ClearPlugin_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，请先取消。", ToastKind.Warning); return; }
        _pluginPath = null;
        _plugin = null;
        _loadedPluginPath = null;
        _mcmFile = null;
        _extractionWarnings.Clear();
        _runMode = RunMode.Fresh;
        _needsReexport = false;
        _lastExport = null;
        _lastResult = null;
        _modContextText = string.Empty;
        _modContextAutoText = string.Empty;
        _modContextSourceSummary = string.Empty;
        _modContextNexusUrl = string.Empty;
        _modContextEnabled = true;
        _modContextIsManual = false;
        ModContextOverlay.Visibility = Visibility.Collapsed;
        ClearItemsUi();
        HideExportBanner();
        ResetStepsIdle();
        RunProgress.Value = 0;
        RunStatusText.Text = "等待选择插件";
        PluginEmptyPanel.Visibility = Visibility.Visible;
        PluginSelectedPanel.Visibility = Visibility.Collapsed;
        BrowsePluginButton.Content = "选择插件";
        ClearPluginButton.Visibility = Visibility.Collapsed;
        RefreshCountsUi();
        UpdateActionButtons();
    }

    private void ClearItemsUi()
    {
        _selectedItem = null;
        ResultsGrid.SelectedItem = null;
        _items = new List<TranslationItem>();
        _itemsView = new ListCollectionView(_items) { Filter = FilterItem };
        ResultsGrid.ItemsSource = _itemsView;
        DetailPanel.Visibility = Visibility.Collapsed;
        ResultsDataPanel.Visibility = Visibility.Collapsed;
        ResultsEmptyPanel.Visibility = Visibility.Visible;
    }

    // =====================================================================
    // Pipeline steps
    // =====================================================================
    private void ResetStepsIdle()
    {
        for (var i = 0; i < 4; i++) SetStep(i, StepState.Idle, "等待开始");
    }

    private void SetStep(int index, StepState state, string? detail = null)
    {
        _stepStates[index] = state;
        if (detail != null) _stepDetails[index].Text = detail;
        var border = _stepBorders[index];
        var circle = _stepCircles[index];
        var glyph = _stepGlyphs[index];
        var title = _stepTitles[index];
        var detailBlock = _stepDetails[index];
        switch (state)
        {
            case StepState.Active:
                border.Background = BrushFromHex("#201B12");
                border.BorderBrush = BrushHelper.Get("GoldBorder");
                circle.Background = BrushHelper.Get("Gold");
                glyph.Foreground = BrushFromHex("#1B160C");
                glyph.Text = (index + 1).ToString(CultureInfo.InvariantCulture);
                title.Foreground = BrushHelper.Get("GoldBright");
                detailBlock.Foreground = BrushHelper.Get("GoldSoft");
                break;
            case StepState.Done:
                border.Background = BrushHelper.Get("CardBgAlt");
                border.BorderBrush = BrushHelper.Get("SuccessBorder");
                circle.Background = BrushFromHex("#1E3B2E");
                glyph.Foreground = BrushHelper.Get("Success");
                glyph.Text = "\uE73E";
                glyph.FontFamily = (FontFamily)FindResource("IconFont");
                title.Foreground = BrushHelper.Get("TextPrimary");
                detailBlock.Foreground = BrushHelper.Get("TextMuted");
                break;
            case StepState.Warning:
                border.Background = BrushHelper.Get("WarningBg");
                border.BorderBrush = BrushHelper.Get("WarningBorder");
                circle.Background = BrushFromHex("#3B2C18");
                glyph.Foreground = BrushHelper.Get("Warning");
                glyph.Text = "\uE7BA";
                glyph.FontFamily = (FontFamily)FindResource("IconFont");
                title.Foreground = BrushHelper.Get("Warning");
                detailBlock.Foreground = BrushHelper.Get("GoldSoft");
                break;
            case StepState.Error:
                border.Background = BrushHelper.Get("DangerBg");
                border.BorderBrush = BrushHelper.Get("DangerBorder");
                circle.Background = BrushFromHex("#3C1F21");
                glyph.Foreground = BrushHelper.Get("Danger");
                glyph.Text = "\uE783";
                glyph.FontFamily = (FontFamily)FindResource("IconFont");
                title.Foreground = BrushHelper.Get("Danger");
                detailBlock.Foreground = BrushFromHex("#D7A2A4");
                break;
            default:
                border.Background = BrushHelper.Get("CardBgAlt");
                border.BorderBrush = BrushHelper.Get("BorderSubtle");
                circle.Background = BrushFromHex("#20252F");
                glyph.Foreground = BrushHelper.Get("TextMuted");
                glyph.FontFamily = (FontFamily)FindResource("UiFont");
                glyph.Text = (index + 1).ToString(CultureInfo.InvariantCulture);
                title.Foreground = BrushHelper.Get("TextSecondary");
                detailBlock.Foreground = BrushHelper.Get("TextDim");
                break;
        }
        // Done/Warning/Error glyphs use the icon font; Active/Idle use the UI font.
        if (state is StepState.Active or StepState.Idle) glyph.FontFamily = (FontFamily)FindResource("UiFont");
        else glyph.FontFamily = (FontFamily)FindResource("IconFont");
        glyph.FontSize = state is StepState.Done or StepState.Warning or StepState.Error ? 12 : 12;
    }

    private int DsdItemCount => _items.Count(i => !i.IsMcm);
    private int McmItemCount => _items.Count(i => i.IsMcm);

    private string ExtractStepDetail()
    {
        var mcm = McmItemCount;
        return $"{(_plugin?.RecordCount ?? 0):N0} 条记录 · {DsdItemCount} 个 DSD 字段" + (mcm > 0 ? $" · MCM {mcm} 条" : "");
    }

    private string MatchStepDetail()
    {
        var counts = TranslationChecks.Count(_items);
        return $"词典命中 {counts.DictHits} · 待模型 {counts.Pending} · 无需翻译 {counts.Skipped}";
    }

    private void ApplyExtractionStepDetails()
    {
        if (_items.Count == 0) return;
        Step0Detail.Text = ExtractStepDetail();
        Step1Detail.Text = MatchStepDetail();
    }

    private void EnsureEarlyStepsDone()
    {
        if (_items.Count == 0) return;
        if (_stepStates[0] != StepState.Done)
            SetStep(0, StepState.Done, ExtractStepDetail());
        else
            Step0Detail.Text = ExtractStepDetail();
        var step1Detail = MatchStepDetail();
        if (_stepStates[1] != StepState.Done) SetStep(1, StepState.Done, step1Detail);
        else Step1Detail.Text = step1Detail;
    }

    private void OnPipelineProgress(PipelineStageProgress p)
    {
        if (!_isRunning) return;
        RunStatusText.Text = p.Message;
        if (p.Percent.HasValue) RunProgress.Value = Math.Clamp(p.Percent.Value * 100, 0, 100);
        switch (p.Stage)
        {
            case "extract":
                SetStep(0, StepState.Active, TextUtil.Truncate(p.Message, 30));
                break;
            case "match":
                if (_stepStates[0] != StepState.Done)
                    SetStep(0, StepState.Done, _plugin != null ? $"{_plugin.RecordCount:N0} 条记录" : "解析完成");
                SetStep(1, StepState.Active, "正在匹配和光词典…");
                break;
            case "translate":
                EnsureEarlyStepsDone();
                SetStep(2, StepState.Active, TextUtil.Truncate(p.Message, 34));
                if (_stepStates[3] == StepState.Idle) Step3Detail.Text = "等待翻译完成";
                break;
            case "validate":
                EnsureEarlyStepsDone();
                var c = TranslationChecks.Count(_items);
                SetStep(2, StepState.Done, c.ModelItems > 0 ? $"模型翻译 {c.ModelItems} 条" : "无需调用模型");
                SetStep(3, StepState.Active, McmItemCount > 0 ? "检查完整性 / JSON 与 MCM 文件…" : "检查完整性 / JSON 格式…");
                break;
            case "export":
                EnsureEarlyStepsDone();
                SetStep(2, StepState.Done, TranslationChecks.Count(_items).ModelItems > 0 ? $"模型翻译 {TranslationChecks.Count(_items).ModelItems} 条" : "无需调用模型");
                SetStep(3, StepState.Active, "生成 MO2 文件夹与 ZIP…");
                break;
        }
        RefreshCountsUi();
    }

    private void RefreshCountsUi()
    {
        if (!_ready) return;
        var c = TranslationChecks.Count(_items);
        if (_items.Count == 0)
        {
            ResultsSummaryText.Text = "尚未提取";
        }
        else
        {
            var scope = McmItemCount > 0 ? $"{c.Total} 条（DSD {DsdItemCount} · MCM {McmItemCount}）" : $"{c.Total} 条";
            ResultsSummaryText.Text = $"{scope} · 词典 {c.DictHits} · 模型 {c.ModelItems} · 无需翻译 {c.Skipped}" + (c.Manual > 0 ? $" · 人工 {c.Manual}" : "") + (c.Warnings > 0 ? $" · 需复核 {c.Warnings}" : "") + (c.Errors > 0 ? $" · 失败 {c.Errors}" : "");
            ApplyExtractionStepDetails();
        }
        FilterAll.Content = $"全部 {c.Total}";
        FilterDict.Content = $"和光词典 {c.DictHits}";
        FilterModel.Content = $"模型翻译 {c.ModelItems}";
        FilterSkipped.Content = $"无需翻译 {c.Skipped}";
        FilterIssue.Content = $"需复核 / 失败 {c.Warnings + c.Errors}";
    }

    private void RefreshConfigStrip()
    {
        var srcCount = _termbase.GetSources().Count(s => !s.IsManual);
        ConfigTermText.Text = _termbase.UniqueTermCount > 0 ? $"{_termbase.UniqueTermCount:N0} 条术语 · {srcCount} 个词典" : "尚未导入和光词典";
        SidebarTermbaseText.Text = _termbase.UniqueTermCount > 0 ? $"{_termbase.UniqueTermCount:N0} 条" : "未导入";
        var providerLabel = _settings.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? "OpenAI 兼容" : "Ollama";
        var shortProvider = _settings.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase) ? "OpenAI" : "Ollama";
        var model = string.IsNullOrWhiteSpace(_settings.Model) ? "未配置模型" : _settings.Model;
        ConfigModelText.Text = $"{providerLabel} · {model}";
        SidebarModelText.Text = $"{shortProvider} · {model}";
        SidebarModelDot.Fill = BrushHelper.Get(string.IsNullOrWhiteSpace(_settings.Model) ? "Warning" : "Success");
        ConfigOutputText.Text = _settings.OutputDirectory;
    }

    // =====================================================================
    // Mod background for the local model (auto from TES4 SNAM + README files, or user-edited)
    // =====================================================================
    private static string ModContextKey(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();

    private static string DescribeAutoContext(ModContextResult auto)
        => auto.Sources.Count == 0
            ? "未自动读取到介绍：可在下方手动粘贴 Mod 介绍，或把 README / 说明 / 介绍文件放到插件同目录。"
            : "自动来源：" + string.Join("、", auto.Sources);

    private void LoadSavedModContexts()
    {
        try
        {
            if (!File.Exists(AppPaths.ModContextsFile)) return;
            var json = File.ReadAllText(AppPaths.ModContextsFile, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, SavedModContext>>(json, SettingsJson);
            if (loaded != null) _savedModContexts = new Dictionary<string, SavedModContext>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _savedModContexts = new Dictionary<string, SavedModContext>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveSavedModContexts()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var temp = AppPaths.ModContextsFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_savedModContexts, SettingsJson), new UTF8Encoding(false));
            File.Move(temp, AppPaths.ModContextsFile, overwrite: true);
        }
        catch (Exception ex)
        {
            ShowToast("模组背景保存失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void LoadModContextForPlugin(PluginInfo probe, string fullPath)
    {
        var auto = ModContextLoader.BuildAutoContext(probe);
        _modContextAutoText = auto.Text;
        _modContextSourceSummary = DescribeAutoContext(auto);
        _modContextNexusUrl = string.Empty;
        if (_savedModContexts.TryGetValue(ModContextKey(fullPath), out var saved))
        {
            _modContextEnabled = saved.Enabled;
            _modContextNexusUrl = saved.NexusUrl ?? string.Empty;
            var savedText = saved.Text ?? string.Empty;
            var isManual = saved.IsManual || (!string.IsNullOrEmpty(savedText) && !string.Equals(savedText, saved.AutoText ?? string.Empty, StringComparison.Ordinal));
            if (isManual)
            {
                _modContextText = savedText;
                _modContextIsManual = true;
            }
            else
            {
                _modContextIsManual = false;
                if (_modContextAutoText.Length == 0 && savedText.Length > 0)
                {
                    _modContextAutoText = string.IsNullOrEmpty(saved.AutoText) ? savedText : saved.AutoText;
                    _modContextText = _modContextAutoText;
                }
                else
                {
                    _modContextText = _modContextAutoText;
                }
            }
        }
        else
        {
            _modContextText = _modContextAutoText;
            _modContextEnabled = true;
            _modContextIsManual = false;
        }
        UpdateModContextButton();
    }

    private void RefreshAutoContextAfterExtraction(PluginInfo plugin)
    {
        if (_modContextIsManual) return;
        var auto = ModContextLoader.BuildAutoContext(plugin);
        if (string.Equals(auto.Text, _modContextAutoText, StringComparison.Ordinal)) return;
        _modContextAutoText = auto.Text;
        _modContextSourceSummary = DescribeAutoContext(auto);
        _modContextText = auto.Text;
        UpdateModContextButton();
    }

    private string? BuildEffectiveModContext()
        => _modContextEnabled && !string.IsNullOrWhiteSpace(_modContextText) ? _modContextText : null;

    private void UpdateModContextButton()
    {
        if (ModContextButton == null) return;
        ModContextButton.IsEnabled = !_isRunning && !string.IsNullOrEmpty(_pluginPath);
        var text = _modContextText.Trim();
        if (text.Length == 0)
        {
            ModContextButton.Content = "模组背景";
            ModContextButton.ToolTip = "为本地模型提供这个 Mod 的介绍与背景，提升语境和术语理解。点击添加或自动读取介绍。";
        }
        else if (!_modContextEnabled)
        {
            ModContextButton.Content = "模组背景 · 未启用";
            ModContextButton.ToolTip = $"已保存 {text.Length} 字模组背景，但当前未发送给本地模型。点击查看或启用。";
        }
        else
        {
            ModContextButton.Content = "模组背景 · 已加载";
            ModContextButton.ToolTip = $"已加载 {text.Length} 字模组背景，翻译时会提供给本地模型。\n{_modContextSourceSummary}";
        }
    }

    private void OpenModContext_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，请等待完成或先取消后再编辑模组背景。", ToastKind.Warning); return; }
        if (string.IsNullOrEmpty(_pluginPath)) { ShowToast("请先选择插件。", ToastKind.Warning); return; }
        _contextOverlayLoading = true;
        ModContextPluginText.Text = $"当前插件：{_plugin?.FileName ?? Path.GetFileName(_pluginPath)}";
        _overlaySourceSummary = string.IsNullOrEmpty(_modContextSourceSummary) ? "未自动读取到介绍" : _modContextSourceSummary;
        ModContextSourceText.Text = _overlaySourceSummary + (_modContextIsManual ? " · 当前为手动编辑内容" : (string.IsNullOrEmpty(_modContextText) ? " · 尚未设置" : " · 当前为自动读取内容"));
        ModContextEnabledCheck.IsChecked = _modContextEnabled;
        ModContextEditBox.Text = _modContextText;
        _overlayUseAuto = !_modContextIsManual && string.Equals(_modContextText, _modContextAutoText, StringComparison.Ordinal);
        _overlayNexusUrl = _modContextNexusUrl;
        ModContextNexusUrlBox.Text = _overlayNexusUrl;
        ModContextNexusHint.Visibility = string.IsNullOrEmpty(ModContextNexusUrlBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        UpdateModContextCount();
        _contextOverlayLoading = false;
        ModContextOverlay.Visibility = Visibility.Visible;
        ModContextEditBox.Focus();
        ModContextEditBox.CaretIndex = ModContextEditBox.Text.Length;
    }

    private void CloseModContext_Click(object sender, RoutedEventArgs e)
    {
        ModContextOverlay.Visibility = Visibility.Collapsed;
        ModelsPopup.IsOpen = false;
    }

    private void UpdateModContextCount()
    {
        if (ModContextCountText == null || ModContextEditBox == null) return;
        var len = TextUtil.NormalizeNewlines(ModContextEditBox.Text ?? string.Empty).Trim().Length;
        ModContextCountText.Text = $"{len} / {ModContextLimits.MaxChars} 字";
        ModContextCountText.Foreground = len > ModContextLimits.MaxChars ? BrushHelper.Get("Danger") : BrushHelper.Get("TextMuted");
    }

    private void ModContextEditBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateModContextCount();
        if (_contextOverlayLoading) return;
        _overlayUseAuto = false;
    }

    private void ModContextAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_pluginPath == null) return;
        var info = _plugin ?? ProbePluginHeader(_pluginPath);
        var auto = ModContextLoader.BuildAutoContext(info);
        _modContextAutoText = auto.Text;
        _overlaySourceSummary = DescribeAutoContext(auto);
        _contextOverlayLoading = true;
        ModContextEditBox.Text = auto.Text;
        _contextOverlayLoading = false;
        _overlayUseAuto = true;
        _overlayNexusUrl = string.Empty;
        ModContextSourceText.Text = _overlaySourceSummary + (auto.Text.Length == 0 ? " · 尚未设置" : " · 当前为自动读取内容");
        UpdateModContextCount();
        ShowToast(auto.Sources.Count == 0
            ? "未在插件或同目录说明文件中找到介绍，可手动粘贴 Mod 介绍。"
            : $"已重新读取模组背景（来源：{string.Join("、", auto.Sources)}）。",
            auto.Sources.Count == 0 ? ToastKind.Warning : ToastKind.Info);
    }

    private void ModContextImport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入模组介绍 / 说明文件",
            Filter = "模组介绍 / 说明文件 (*.txt;*.md;*.html;*.htm;*.xml)|*.txt;*.md;*.markdown;*.html;*.htm;*.xml|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var text = ModContextLoader.ReadContextFile(dialog.FileName, ModContextLimits.MaxChars);
            if (text.Length == 0) throw new InvalidDataException("文件中没有可用的文字内容。");
            _contextOverlayLoading = true;
            ModContextEditBox.Text = text;
            _contextOverlayLoading = false;
            _overlayUseAuto = false;
            _overlaySourceSummary = $"手动导入：{Path.GetFileName(dialog.FileName)}";
            _overlayNexusUrl = string.Empty;
            ModContextSourceText.Text = _overlaySourceSummary + (text.EndsWith("…", StringComparison.Ordinal) ? $"（已截取前 {ModContextLimits.MaxChars} 字）" : "") + " · 点击「保存并应用」后生效";
            UpdateModContextCount();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowToast("读取说明文件失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void ModContextClear_Click(object sender, RoutedEventArgs e)
    {
        ModContextEditBox.Text = string.Empty;
        _overlayUseAuto = false;
        _overlayNexusUrl = string.Empty;
        _overlaySourceSummary = "手动编辑";
        ModContextSourceText.Text = "已清空编辑框 · 点击「保存并应用」后生效";
    }

    private void SaveModContext_Click(object sender, RoutedEventArgs e)
    {
        if (_pluginPath == null) return;
        var text = ModContextLoader.CleanContextText(ModContextEditBox.Text, 1_000_000);
        if (text.Length > ModContextLimits.MaxChars)
        {
            ShowToast($"模组背景最多 {ModContextLimits.MaxChars} 字，当前 {text.Length} 字，请精简后再保存。", ToastKind.Warning);
            return;
        }
        var enabled = ModContextEnabledCheck.IsChecked == true;
        var isManual = !_overlayUseAuto && !string.Equals(text, _modContextAutoText, StringComparison.Ordinal);
        _modContextText = text;
        _modContextEnabled = enabled;
        _modContextIsManual = isManual;
        _modContextSourceSummary = !string.IsNullOrEmpty(_overlaySourceSummary) ? _overlaySourceSummary : _modContextSourceSummary;
        _modContextNexusUrl = _overlayUseAuto ? string.Empty : _overlayNexusUrl;
        _savedModContexts[ModContextKey(_pluginPath)] = new SavedModContext
        {
            Text = text, AutoText = _modContextAutoText, IsManual = isManual, Enabled = enabled,
            NexusUrl = _modContextNexusUrl, UpdatedAtUtc = DateTime.UtcNow,
        };
        SaveSavedModContexts();
        ModContextOverlay.Visibility = Visibility.Collapsed;
        UpdateModContextButton();
        if (text.Length == 0)
            ShowToast("模组背景已清空，翻译时不会附带背景介绍。", ToastKind.Info);
        else if (!enabled)
            ShowToast($"模组背景已保存（{text.Length} 字），但当前未启用发送。", ToastKind.Info);
        else
            ShowToast($"模组背景已保存（{text.Length} 字），翻译时会提供给本地模型。", ToastKind.Success);
    }

    // =====================================================================
    // Nexus Mods page: read (public API v3) / use as mod background / edit & write back
    // =====================================================================
    private NexusOptions BuildNexusOptions()
    {
        var envBase = Environment.GetEnvironmentVariable("DRAGONSCROLL_NEXUS_API_BASE");
        return new NexusOptions
        {
            ApiKey = _settings.NexusApiKey ?? string.Empty,
            UseSystemProxy = _settings.NexusUseSystemProxy,
            BaseUrl = string.IsNullOrWhiteSpace(envBase) ? NexusOptions.DefaultBaseUrl : envBase.Trim(),
            TimeoutSeconds = 30,
        };
    }

    private void SetNexusReadStatus(string text, string brushKey = "TextMuted")
    {
        if (NexusReadStatusText == null) return;
        NexusReadStatusText.Text = text;
        NexusReadStatusText.Foreground = BrushHelper.Get(brushKey);
    }

    private void ModContextNexusUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ModContextNexusHint == null) return;
        ModContextNexusHint.Visibility = string.IsNullOrEmpty(ModContextNexusUrlBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ModContextNexusRead_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，请稍候。", ToastKind.Warning); return; }
        if (string.IsNullOrEmpty(_pluginPath)) return;
        var url = ModContextNexusUrlBox.Text.Trim();
        if (!NexusUrlParser.TryParse(url, out var game, out var id, out var error))
        {
            ModContextSourceText.Text = error;
            ShowToast(error, ToastKind.Warning);
            return;
        }
        ModContextNexusReadButton.IsEnabled = false;
        ModContextNexusReadButton.Content = "读取中…";
        ModContextSourceText.Text = "正在读取 Nexus 页面…";
        try
        {
            var options = BuildNexusOptions();
            using var client = NexusClient.Create(options);
            var page = await client.GetModAsync(game, id, options);
            var plain = page.PlainDescription;
            var context = ModContextLoader.CleanContextText(plain, ModContextLimits.MaxChars);
            if (context.Length == 0) throw new NexusException(NexusErrorKind.Format, "该 Nexus 页面没有可用的文字描述。");
            _contextOverlayLoading = true;
            ModContextEditBox.Text = context;
            _contextOverlayLoading = false;
            _overlayUseAuto = false;
            _overlayNexusUrl = page.PageUrl;
            _overlaySourceSummary = $"Nexus 页面：{page.Name}（{page.GameDomain} / mod {page.GameScopedId}）";
            var trunc = plain.Length > ModContextLimits.MaxChars ? $" · 已截取前 {ModContextLimits.MaxChars} 字" : "";
            ModContextSourceText.Text = _overlaySourceSummary + trunc + " · 点击「保存并应用」后生效";
            UpdateModContextCount();
            ShowToast($"已从 Nexus 读取页面简介（{context.Length} 字），点击「保存并应用」后用作模组背景。", ToastKind.Success);
        }
        catch (NexusException ex)
        {
            ModContextSourceText.Text = "读取 Nexus 失败：" + ex.Message;
            ShowToast("读取 Nexus 失败：" + ex.Message, ToastKind.Error);
        }
        finally
        {
            ModContextNexusReadButton.IsEnabled = true;
            ModContextNexusReadButton.Content = "从 Nexus 读取";
        }
    }

    private void NexusUrlBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (NexusUrlHint == null) return;
        NexusUrlHint.Visibility = string.IsNullOrEmpty(NexusUrlBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void NexusRead_Click(object sender, RoutedEventArgs e)
    {
        if (_nexusBusy) return;
        var url = NexusUrlBox.Text.Trim();
        if (!NexusUrlParser.TryParse(url, out var game, out var id, out var error))
        {
            SetNexusReadStatus(error, "Danger");
            ShowToast(error, ToastKind.Warning);
            return;
        }
        _nexusBusy = true;
        UpdateNexusButtons();
        SetNexusReadStatus($"正在读取 Nexus 页面（{game} / mod {id}）…", "GoldSoft");
        try
        {
            var options = BuildNexusOptions();
            using var client = NexusClient.Create(options);
            var page = await client.GetModAsync(game, id, options);
            ApplyNexusPage(page);
            SetNexusReadStatus($"已读取页面：{page.Name} · 描述 {page.Description.Length:N0} 字符 · 纯文本 {page.PlainDescription.Length:N0} 字（{page.FetchedAt:HH:mm:ss}）", "Success");
            ShowToast("已读取 Nexus 页面。可用作模组背景，或编辑页面描述后写回。", ToastKind.Success);
        }
        catch (NexusException ex)
        {
            SetNexusReadStatus("读取失败：" + ex.Message, "Danger");
            ShowToast("读取 Nexus 页面失败：" + ex.Message, ToastKind.Error);
        }
        finally
        {
            _nexusBusy = false;
            UpdateNexusButtons();
        }
    }

    private void ApplyNexusPage(NexusModPage page)
    {
        _nexusPage = page;
        _nexusDirty = false;
        _nexusLoadingUi = true;
        NexusDescriptionBox.IsEnabled = true;
        NexusDescriptionBox.Text = page.Description;
        NexusSummaryBox.IsEnabled = true;
        NexusSummaryBox.Text = string.Empty; // API 未返回当前 summary；留空表示写回时不修改它
        NexusTitleText.Text = string.IsNullOrEmpty(page.Name) ? "（无标题）" : page.Name;
        var author = string.IsNullOrEmpty(page.Author) ? page.UploaderName : page.Author;
        var uploader = !string.IsNullOrEmpty(page.UploaderName) && !string.Equals(page.UploaderName, author, StringComparison.OrdinalIgnoreCase) ? $"（上传者：{page.UploaderName}）" : "";
        NexusMetaText.Text = $"作者：{(string.IsNullOrEmpty(author) ? "—" : author)}{uploader} · 版本：{(string.IsNullOrEmpty(page.Version) ? "—" : page.Version)}\n游戏域：{page.GameDomain} · 模组页 ID：{page.GameScopedId} · Nexus 内部 ID：{page.GlobalId}\n{page.PageUrl}";
        NexusOpenBrowserButton.IsEnabled = true;
        NexusOpenBrowserButton.Tag = page.PageUrl;
        _nexusLoadingUi = false;
        UpdateNexusPreview();
        UpdateNexusButtons();
    }

    private void UpdateNexusPreview()
    {
        if (NexusPreviewBox == null) return;
        var raw = NexusDescriptionBox.Text ?? string.Empty;
        var plain = NexusTextUtil.BbcodeToPlainText(raw);
        _nexusLoadingUi = true;
        NexusPreviewBox.Text = plain;
        _nexusLoadingUi = false;
        NexusEditorCountText.Text = $"{raw.Length:N0} 字符" + (_nexusDirty ? " · 已修改" : "");
        NexusPreviewCountText.Text = $"{plain.Length:N0} 字" + (plain.Length > ModContextLimits.MaxChars ? $"（用作背景时截取前 {ModContextLimits.MaxChars} 字）" : "");
    }

    private void NexusDescriptionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_nexusLoadingUi || _nexusPage == null) return;
        _nexusDirty = true;
        UpdateNexusPreview();
        UpdateNexusButtons();
        SetNexusReadStatus("页面描述已修改，尚未写回 Nexus。点击「写回 Nexus 页面」并确认后生效。", "Warning");
    }

    private void NexusSummaryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_nexusLoadingUi || _nexusPage == null) return;
        _nexusDirty = true;
        UpdateNexusButtons();
    }

    private void UpdateNexusButtons()
    {
        if (NexusReadButton == null) return;
        var hasPage = _nexusPage != null;
        NexusReadButton.IsEnabled = !_nexusBusy;
        NexusReadButton.Content = _nexusBusy ? "处理中…" : "读取页面";
        NexusOpenBrowserButton.IsEnabled = hasPage && !_nexusBusy;
        var summaryText = (NexusSummaryBox.Text ?? string.Empty).Trim();
        NexusWriteButton.IsEnabled = hasPage && !_nexusBusy && (_nexusDirty || summaryText.Length > 0);
        NexusUseAsContextButton.IsEnabled = hasPage && !_nexusBusy && !_isRunning && !string.IsNullOrEmpty(_pluginPath);
        NexusUseAsContextButton.ToolTip = string.IsNullOrEmpty(_pluginPath)
            ? "请先在工作台选择一个插件"
            : (_isRunning ? "正在汉化，请等待完成或取消后再替换模组背景"
                : $"把当前页面的纯文本简介设为「{Path.GetFileName(_pluginPath)}」的模组背景（最多 {ModContextLimits.MaxChars} 字，翻译时发送给本地模型）");
        if (NexusWriteButton != null)
        {
            NexusWriteButton.ToolTip = string.IsNullOrWhiteSpace(_settings.NexusApiKey)
                ? "写回需要个人 API Key：请先到「模型与输出 → Nexus Mods」填写并保存；账号须为该 Mod 团队成员。"
                : "将修改写回 Nexus 页面（会先弹出确认；只更新页面描述和已填写的短简介）";
        }
    }

    private void OpenNexusPageInBrowser_Click(object sender, RoutedEventArgs e)
    {
        if (NexusOpenBrowserButton?.Tag is not string url || string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { ShowToast("无法打开浏览器：" + ex.Message, ToastKind.Error); }
    }

    private void NexusUseAsContext_Click(object sender, RoutedEventArgs e)
    {
        if (_nexusPage == null) return;
        if (string.IsNullOrEmpty(_pluginPath))
        {
            ShowToast("请先在工作台选择一个插件，再把该页面用作模组背景。", ToastKind.Warning);
            return;
        }
        var plain = NexusTextUtil.BbcodeToPlainText(NexusDescriptionBox.Text);
        var context = ModContextLoader.CleanContextText(plain, ModContextLimits.MaxChars);
        if (context.Length == 0) { ShowToast("当前页面描述为空，无法用作模组背景。", ToastKind.Warning); return; }
        _modContextText = context;
        _modContextEnabled = true;
        _modContextIsManual = true;
        _modContextSourceSummary = $"Nexus 页面：{_nexusPage.Name}（{_nexusPage.GameDomain} / mod {_nexusPage.GameScopedId}）";
        _modContextNexusUrl = _nexusPage.PageUrl;
        _savedModContexts[ModContextKey(_pluginPath)] = new SavedModContext
        {
            Text = context, AutoText = _modContextAutoText, IsManual = true, Enabled = true,
            NexusUrl = _modContextNexusUrl, UpdatedAtUtc = DateTime.UtcNow,
        };
        SaveSavedModContexts();
        UpdateModContextButton();
        ShowToast($"已将 Nexus 页面简介设为「{Path.GetFileName(_pluginPath)}」的模组背景（{context.Length} 字），翻译时会发送给本地模型。", ToastKind.Success);
    }

    private async void NexusWrite_Click(object sender, RoutedEventArgs e)
    {
        if (_nexusPage == null || _nexusBusy) return;
        if (string.IsNullOrWhiteSpace(_settings.NexusApiKey))
        {
            ShowToast("写回 Nexus 页面需要个人 API Key，请先到「模型与输出 → Nexus Mods」填写并保存。", ToastKind.Warning);
            NavSettings.IsChecked = true;
            return;
        }
        var description = TextUtil.NormalizeNewlines(NexusDescriptionBox.Text ?? string.Empty);
        if (string.IsNullOrWhiteSpace(description)) { ShowToast("页面描述不能为空。", ToastKind.Warning); return; }
        var summaryText = (NexusSummaryBox.Text ?? string.Empty).Trim();
        var summary = summaryText.Length > 0 ? summaryText : null;
        if (summary is { Length: > 350 }) { ShowToast("短简介最多 350 个字符。", ToastKind.Warning); return; }
        if (!_nexusDirty && summary == null) { ShowToast("没有需要写回的修改。", ToastKind.Info); return; }

        var changes = summary != null ? "页面描述（description）与短简介（summary）" : "页面描述（description）";
        var confirm = MessageBox.Show(
            $"确定要把修改写回 Nexus Mod 页面吗？\n\n页面：{_nexusPage.Name}\n链接：{_nexusPage.PageUrl}\n\n将更新：{changes}\n不会改动文件、图片、评论或其他字段。\n\n要求当前 API Key 对应账号是该 Mod 的作者或团队成员；写入后无法由本软件自动撤销。",
            "写回 Nexus 页面", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        _nexusBusy = true;
        UpdateNexusButtons();
        SetNexusReadStatus("正在写入 Nexus 页面…", "GoldSoft");
        try
        {
            var options = BuildNexusOptions();
            using var client = NexusClient.Create(options);
            await client.EditModAsync(_nexusPage.GlobalId, summary, description, options);
            _nexusPage.Description = description;
            if (summary != null) _nexusPage.Summary = summary;
            _nexusDirty = false;
            _nexusLoadingUi = true;
            NexusSummaryBox.Text = string.Empty; // 写回成功后清空；后续再次修改不会重复提交旧 summary
            _nexusLoadingUi = false;
            UpdateNexusPreview();
            SetNexusReadStatus($"已写回 Nexus 页面：{_nexusPage.Name}（{DateTime.Now:HH:mm:ss}）。可点击链接在浏览器中确认结果。", "Success");
            ShowToast("Nexus 页面已更新成功。", ToastKind.Success);
        }
        catch (NexusException ex)
        {
            SetNexusReadStatus("写回失败：" + ex.Message, "Danger");
            ShowToast("写回 Nexus 页面失败：" + ex.Message, ToastKind.Error);
        }
        finally
        {
            _nexusBusy = false;
            UpdateNexusButtons();
        }
    }

    // =====================================================================
    // Running the pipeline
    // =====================================================================
    private void UpdateActionButtons()
    {
        if (StartButton == null) return;
        UpdateTermbaseDeleteButtons();
        UpdateMemoryButtons();
        if (_isRunning)
        {
            StartButton.IsEnabled = false;
            StartButton.Content = "处理中…";
            CancelButton.Visibility = Visibility.Visible;
            CancelButton.IsEnabled = true;
            BrowsePluginButton.IsEnabled = false;
            ClearPluginButton.IsEnabled = false;
            ExportButton.Visibility = Visibility.Collapsed;
            ImportDictionaryButton.IsEnabled = false;
            ImportDictionaryFolderButton.IsEnabled = false;
            UpdateModContextButton();
            UpdateNexusButtons();
            return;
        }
        if (!_isImportingDictionaries)
        {
            ImportDictionaryButton.IsEnabled = true;
            ImportDictionaryFolderButton.IsEnabled = true;
        }
        BrowsePluginButton.IsEnabled = true;
        ClearPluginButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Collapsed;
        StartButton.IsEnabled = !string.IsNullOrEmpty(_pluginPath);
        StartButton.Content = _runMode switch
        {
            RunMode.Continue => "继续翻译",
            RunMode.Completed => "重新汉化",
            _ => _items.Count > 0 ? "重新开始汉化" : "开始汉化",
        };
        if (_items.Count == 0 || _runMode != RunMode.Completed)
        {
            ExportButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            ExportButton.Visibility = Visibility.Visible;
            var allComplete = _items.All(i => i.Source != TranslationSource.Pending && i.State != TranslationState.Error && !string.IsNullOrEmpty(i.Translation));
            ExportButton.IsEnabled = allComplete;
            ExportButton.Content = _needsReexport ? "校验并重新导出" : (_lastExport != null ? "重新导出" : "导出 MO2 Mod");
        }
        UpdateModContextButton();
        UpdateNexusButtons();
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) return;
        if (string.IsNullOrEmpty(_pluginPath) || !File.Exists(_pluginPath))
        {
            ShowToast("请先选择一个 ESP / ESM / ESL 插件文件。", ToastKind.Warning);
            return;
        }
        if (_runMode == RunMode.Continue && _items.Count > 0 && _plugin != null)
            await RunContinueAsync();
        else
            await RunFreshAsync();
    }

    private void BeginRun()
    {
        _isRunning = true;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        UpdateActionButtons();
    }

    private void EndRun()
    {
        _isRunning = false;
        _cts?.Dispose();
        _cts = null;
        if (_plugin != null) ShowPluginCard(_plugin, extracted: true);
        UpdateActionButtons();
    }

    private async Task RunFreshAsync()
    {
        if (_pluginPath == null) return;
        BeginRun();
        _runMode = RunMode.Running;
        _loadedPluginPath = null;
        _plugin = null;
        _extractionWarnings = new List<string>();
        _needsReexport = false;
        _lastExport = null;
        _lastResult = null;
        ClearItemsUi();
        ResetResultFilters();
        HideExportBanner();
        ResetStepsIdle();
        RunProgress.Value = 0;
        RunStatusText.Text = "正在读取并解析插件…";
        var ct = _cts!.Token;
        var progress = CreateProgress();
        try
        {
            var extract = await _pipeline.ExtractAndMatchAsync(_pluginPath, _termbase.Index, _settings.StrictTokens, progress, ct);
            _plugin = extract.Plugin;
            _loadedPluginPath = _pluginPath;
            _extractionWarnings = extract.Warnings;
            if (_mcmFile == null && extract.Items.Any(i => i.IsMcm))
            {
                try { _mcmFile = McmTranslationFile.Find(_pluginPath); } catch { _mcmFile = null; }
            }
            RefreshAutoContextAfterExtraction(_plugin);
            ShowPluginCard(_plugin, extracted: true);
            ReplaceItems(extract.Items);
            RunProgress.Value = 12;
            if (_items.Count == 0)
            {
                SetStep(0, StepState.Done, $"{_plugin.RecordCount:N0} 条记录 · 0 个 DSD 字段");
                SetStep(1, StepState.Warning, "没有可处理的文本");
                SetStep(2, StepState.Idle, "无需调用模型");
                SetStep(3, StepState.Idle, "没有可导出的条目");
                RunProgress.Value = 100;
                RunStatusText.Text = "未找到可翻译的文本字段";
                _runMode = RunMode.Fresh;
                ShowExportPendingBanner("未找到可翻译的文本", "该插件可能只包含脚本或不含可提取文本的记录；如果 MCM 菜单文本位于插件同目录的 Interface/Translations/<插件名>_English.txt，也会被自动识别。原插件未被修改；可查看「使用指南」了解支持的字段与 MCM 翻译规则。", warning: true, error: false);
                RefreshCountsUi();
                ShowToast("未找到可翻译的文本字段。", ToastKind.Warning);
                return;
            }
            ApplyExtractionStepDetails();
            SetStep(2, StepState.Active, "正在准备本地模型翻译…");
            SetStep(3, StepState.Idle, "等待翻译完成");
            RefreshCountsUi();

            var result = await _pipeline.TranslateAndFinalizeAsync(_items, _plugin, _extractionWarnings, _settings, _termbase.Index, _settings.AutoExport, progress, ct, BuildEffectiveModContext());
            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
            HandleCanceled();
        }
        catch (Exception ex)
        {
            HandleRunException(ex);
        }
        finally
        {
            EndRun();
        }
    }

    private async Task RunContinueAsync()
    {
        if (_plugin == null || _items.Count == 0) return;
        BeginRun();
        _runMode = RunMode.Running;
        _needsReexport = false;
        _lastExport = null;
        _lastResult = null;
        HideExportBanner();
        SetStep(0, StepState.Done, ExtractStepDetail());
        SetStep(1, StepState.Done, MatchStepDetail());
        SetStep(2, StepState.Active, "正在继续翻译未完成条目…");
        SetStep(3, StepState.Idle, "等待翻译完成");
        RunProgress.Value = 12;
        RunStatusText.Text = "正在继续翻译…";
        RefreshCountsUi();
        var ct = _cts!.Token;
        var progress = CreateProgress();
        try
        {
            var result = await _pipeline.TranslateAndFinalizeAsync(_items, _plugin, _extractionWarnings, _settings, _termbase.Index, _settings.AutoExport, progress, ct, BuildEffectiveModContext());
            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
            HandleCanceled();
        }
        catch (Exception ex)
        {
            HandleRunException(ex);
        }
        finally
        {
            EndRun();
        }
    }

    private Action<PipelineStageProgress> CreateProgress()
    {
        return p =>
        {
            if (Dispatcher.CheckAccess()) OnPipelineProgress(p);
            else Dispatcher.Invoke(() => OnPipelineProgress(p));
        };
    }

    private void ReplaceItems(IReadOnlyList<TranslationItem> items)
    {
        _selectedItem = null;
        ResultsGrid.SelectedItem = null;
        DetailPanel.Visibility = Visibility.Collapsed;
        // Swap in a new list + view in one step: much faster than adding tens of thousands of items one by one,
        // and avoids WPF's "cannot query CollectionView while Refresh is deferred" restriction.
        _items = new List<TranslationItem>(items);
        _itemsView = new ListCollectionView(_items) { Filter = FilterItem };
        ResultsGrid.ItemsSource = _itemsView;
        var hasItems = _items.Count > 0;
        ResultsEmptyPanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        ResultsDataPanel.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        RefreshCountsUi();
        RefreshResultsFilter();
    }

    private void ApplyResult(PipelineRunResult result)
    {
        _lastResult = result;
        var counts = result.Counts;
        EnsureEarlyStepsDone();
        RefreshCountsUi();
        if (result.Complete)
        {
            SetStep(2, StepState.Done, counts.ModelItems > 0 ? $"模型翻译 {counts.ModelItems} 条" : "无需调用模型");
            if (result.Exported && result.Export != null)
            {
                _lastExport = result.Export;
                _needsReexport = false;
                _runMode = RunMode.Completed;
                var exportBits = new List<string>();
                if (result.Export.EntryCount > 0) exportBits.Add($"DSD {result.Export.EntryCount} 条");
                if (result.Export.McmEntryCount > 0) exportBits.Add($"MCM {result.Export.McmEntryCount} 条");
                var exportSummary = exportBits.Count > 0 ? string.Join(" + ", exportBits) : "0 条";
                SetStep(3, StepState.Done, $"{exportSummary} · 校验通过 · 已导出");
                ShowExportSuccessBanner(result.Export);
                RunProgress.Value = 100;
                RunStatusText.Text = result.Message;
                ShowToast($"汉化完成，已生成 {result.Export.ModName}.zip（{exportSummary}）", ToastKind.Success);
            }
            else if (result.Errors.Count > 0)
            {
                _lastExport = null;
                _needsReexport = true;
                _runMode = RunMode.Completed;
                SetStep(3, StepState.Error, "校验通过，但写入输出目录失败");
                ShowExportPendingBanner("写入输出目录失败", result.Message + " 可修改输出目录或关闭占用文件的程序后，点击「重试导出」。", warning: false, error: true);
                RunStatusText.Text = "校验通过，但导出失败";
                ShowToast("导出失败，请检查输出目录。", ToastKind.Error);
            }
            else
            {
                _lastExport = null;
                _needsReexport = true;
                _runMode = RunMode.Completed;
                var checks = new List<string>();
                if (DsdItemCount > 0) checks.Add("DSD JSON 校验通过");
                if (McmItemCount > 0) checks.Add("MCM/Interface 翻译文件校验通过");
                SetStep(3, StepState.Done, string.Join(" · ", checks) + " · 等待导出");
                ShowExportPendingBanner("翻译与校验已完成", $"{counts.Total} 条文本已全部完成，{string.Join("、", checks)}。点击「导出 MO2 Mod」生成可直接安装到 MO2 的文件夹与 ZIP。", warning: false, error: false);
                RunProgress.Value = Math.Max(RunProgress.Value, 96);
                RunStatusText.Text = result.Message;
                ShowToast("翻译与校验完成，点击「导出 MO2 Mod」生成汉化包。", ToastKind.Success);
            }
        }
        else
        {
            _lastExport = null;
            _needsReexport = false;
            var jsonError = result.Errors.Any(e => e.Contains("JSON") || e.Contains("缺少 index") || e.Contains("editor_id"));
            if (counts.Errors > 0 || counts.Pending > 0)
            {
                var step2Detail = counts.Errors > 0 && counts.Errors == counts.Pending
                    ? $"{counts.Errors} 条待重试（上轮翻译失败）"
                    : $"失败 {counts.Errors} 条 · 待处理 {counts.Pending} 条";
                SetStep(2, StepState.Error, step2Detail);
            }
            SetStep(3, StepState.Error, jsonError ? "DSD JSON 校验失败" : "校验未通过 · 翻译不完整");
            var completedItems = _items.Count(i => i.Source != TranslationSource.Pending);
            RunProgress.Value = _items.Count == 0 ? 0 : 10 + 80.0 * completedItems / _items.Count;
            _runMode = RunMode.Continue;
            ShowExportPendingBanner(jsonError ? "DSD JSON 校验失败" : "翻译尚未完成", result.Message + " 已完成的译文会保留；请检查本地模型或设置后点击「继续翻译」重试未完成条目。", warning: false, error: true);
            RunStatusText.Text = jsonError ? "JSON 校验失败" : "翻译未完成";
            ShowToast("翻译未完成，未生成汉化包。", ToastKind.Error);
        }
        RefreshCountsUi();
        // Select the first item needing attention (or the first item) so the detail panel opens with useful context.
        var pick = _items.FirstOrDefault(i => i.HasIssue) ?? _items.FirstOrDefault();
        if (pick != null)
        {
            ResultsGrid.SelectedItem = pick;
            ResultsGrid.ScrollIntoView(pick);
            ShowDetail(pick);
        }
    }

    private void HandleCanceled()
    {
        if (_items.Count == 0)
        {
            _runMode = RunMode.Fresh;
            ResetStepsIdle();
            RunProgress.Value = 0;
            RunStatusText.Text = "已取消";
            ShowToast("已取消本次操作。", ToastKind.Info);
            RefreshCountsUi();
            return;
        }
        foreach (var item in _items.Where(i => i.State == TranslationState.Translating)) item.State = TranslationState.Pending;
        _runMode = RunMode.Continue;
        _needsReexport = false;
        _lastExport = null;
        RefreshCountsUi();
        var counts = TranslationChecks.Count(_items);
        SetStep(2, StepState.Warning, $"已取消 · 已完成 {counts.DictHits + counts.ModelItems + counts.Skipped} · 待处理 {counts.Pending}");
        SetStep(3, StepState.Idle, "等待继续翻译");
        var completedItems = _items.Count(i => i.Source != TranslationSource.Pending);
        RunProgress.Value = _items.Count == 0 ? 0 : 10 + 80.0 * completedItems / _items.Count;
        ShowExportPendingBanner("已取消本次翻译", "已完成的译文会保留，未处理的条目保持待翻译状态。点击「继续翻译」从断点继续。", warning: true, error: false);
        RunStatusText.Text = "已取消，可点击「继续翻译」";
        ShowToast("已取消，已完成的译文已保留。", ToastKind.Info);
    }

    private void HandleRunException(Exception ex)
    {
        _needsReexport = false;
        _lastExport = null;
        if (_items.Count > 0)
        {
            _runMode = RunMode.Continue;
            SetStep(2, StepState.Error, "运行出现异常");
            SetStep(3, StepState.Error, "未生成汉化包");
        }
        else
        {
            _runMode = RunMode.Fresh;
            SetStep(0, StepState.Error, "解析失败");
        }
        ShowExportPendingBanner("运行出现异常", ex.Message, warning: false, error: true);
        RunStatusText.Text = "运行异常：" + ex.Message;
        RefreshCountsUi();
        ShowToast("运行失败：" + ex.Message, ToastKind.Error);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => CancelCurrent();

    private void CancelCurrent()
    {
        if (!_isRunning || _cts == null) return;
        RunStatusText.Text = "正在取消…";
        CancelButton.IsEnabled = false;
        try { _cts.Cancel(); } catch { }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning || _plugin == null || _items.Count == 0) return;
        if (_items.Any(i => i.Source == TranslationSource.Pending || i.State == TranslationState.Error || string.IsNullOrEmpty(i.Translation)))
        {
            ShowToast("仍有未完成的条目，请先点击「继续翻译」。", ToastKind.Warning);
            return;
        }
        BeginRun();
        _runMode = RunMode.Running;
        HideExportBanner();
        _lastExport = null;
        _needsReexport = false;
        SetStep(0, StepState.Done, $"{_plugin.RecordCount:N0} 条记录");
        ApplyExtractionStepDetails();
        var counts = TranslationChecks.Count(_items);
        SetStep(2, StepState.Done, counts.ModelItems > 0 ? $"模型翻译 {counts.ModelItems} 条" : "无需调用模型");
        SetStep(3, StepState.Active, "正在校验并导出 MO2 Mod…");
        RunStatusText.Text = "正在校验并导出 MO2 Mod…";
        RunProgress.Value = 92;
        var ct = _cts!.Token;
        var progress = CreateProgress();
        try
        {
            var result = await _pipeline.FinalizeAndExportAsync(_items, _plugin, _extractionWarnings, _settings, autoExport: true, progress, null, ct);
            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
            HandleCanceled();
        }
        catch (Exception ex)
        {
            HandleRunException(ex);
        }
        finally
        {
            EndRun();
        }
    }

    // =====================================================================
    // Export banner / actions
    // =====================================================================
    private void HideExportBanner() => ExportBanner.Visibility = Visibility.Collapsed;

    private void ShowExportSuccessBanner(ExportResult export)
    {
        ExportBanner.Visibility = Visibility.Visible;
        ExportBanner.Background = BrushHelper.Get("SuccessBg");
        ExportBanner.BorderBrush = BrushHelper.Get("SuccessBorder");
        ExportBannerIcon.Text = "\uE73E";
        ExportBannerIcon.Foreground = BrushHelper.Get("Success");
        ExportBannerTitle.Foreground = BrushHelper.Get("Success");
        ExportBannerTitle.Text = "已生成可直接安装到 MO2 的汉化 Mod";
        var bits = new List<string>();
        if (export.EntryCount > 0) bits.Add($"DSD {export.EntryCount} 条");
        if (export.McmEntryCount > 0) bits.Add($"MCM {export.McmEntryCount} 条");
        var summary = bits.Count > 0 ? string.Join(" + ", bits) : "0 条";
        ExportBannerDetail.Text = $"{export.ModName}.zip · {summary} · 输出目录：{Path.GetDirectoryName(export.ZipPath)}";
        var tip = new StringBuilder();
        tip.AppendLine($"ZIP：{export.ZipPath}");
        if (!string.IsNullOrEmpty(export.JsonPath))
        {
            tip.AppendLine($"JSON：{export.JsonPath}");
            tip.AppendLine($"JSON SHA-256：{export.JsonSha256}");
            tip.AppendLine("JSON 校验：通过（DSD 1.5 规范）");
        }
        if (export.McmEntryCount > 0)
        {
            tip.AppendLine($"MCM/Interface：{export.McmPath}");
            tip.AppendLine($"MCM 文件 SHA-256：{export.McmSha256}");
            tip.AppendLine("MCM 校验：通过（键名、行结构与 {} / \\n 占位符）");
        }
        tip.AppendLine($"ZIP SHA-256：{export.ZipSha256}");
        tip.AppendLine($"导出时间：{export.ExportedAt:yyyy-MM-dd HH:mm:ss}");
        ExportBannerDetail.ToolTip = tip.ToString().TrimEnd();
        OpenFolderButton.Visibility = Visibility.Visible;
        OpenZipButton.Visibility = Visibility.Visible;
        InstallMo2Button.Visibility = Visibility.Visible;
    }

    private void ShowExportPendingBanner(string title, string detail, bool warning, bool error)
    {
        ExportBanner.Visibility = Visibility.Visible;
        if (error)
        {
            ExportBanner.Background = BrushHelper.Get("DangerBg");
            ExportBanner.BorderBrush = BrushHelper.Get("DangerBorder");
            ExportBannerIcon.Text = "\uE783";
            ExportBannerIcon.Foreground = BrushHelper.Get("Danger");
            ExportBannerTitle.Foreground = BrushHelper.Get("Danger");
        }
        else if (warning)
        {
            ExportBanner.Background = BrushHelper.Get("WarningBg");
            ExportBanner.BorderBrush = BrushHelper.Get("WarningBorder");
            ExportBannerIcon.Text = "\uE7BA";
            ExportBannerIcon.Foreground = BrushHelper.Get("Warning");
            ExportBannerTitle.Foreground = BrushHelper.Get("Warning");
        }
        else
        {
            ExportBanner.Background = BrushHelper.Get("InfoBg");
            ExportBanner.BorderBrush = BrushHelper.Get("InfoBorder");
            ExportBannerIcon.Text = "\uE946";
            ExportBannerIcon.Foreground = BrushHelper.Get("Info");
            ExportBannerTitle.Foreground = BrushHelper.Get("Info");
        }
        ExportBannerTitle.Text = title;
        ExportBannerDetail.Text = detail;
        ExportBannerDetail.ToolTip = detail;
        OpenFolderButton.Visibility = Visibility.Collapsed;
        OpenZipButton.Visibility = Visibility.Collapsed;
        InstallMo2Button.Visibility = Visibility.Collapsed;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null) return;
        if (Directory.Exists(_lastExport.ModFolder)) OpenInExplorer(_lastExport.ModFolder);
        else ShowToast("Mod 文件夹不存在，可能已被移动或删除。", ToastKind.Warning);
    }

    private void OpenZip_Click(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null) return;
        if (File.Exists(_lastExport.ZipPath))
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastExport.ZipPath}\"") { UseShellExecute = true }); }
            catch (Exception ex) { ShowToast("无法打开资源管理器：" + ex.Message, ToastKind.Error); }
        }
        else ShowToast("ZIP 文件不存在，可能已被移动或删除。", ToastKind.Warning);
    }

    private void InstallMo2_Click(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null) return;
        if (string.IsNullOrWhiteSpace(_settings.Mo2ModsDirectory) || !Directory.Exists(_settings.Mo2ModsDirectory))
        {
            ShowToast("请先在「模型与输出」中设置有效的 MO2 mods 目录。", ToastKind.Warning);
            NavSettings.IsChecked = true;
            return;
        }
        var target = Path.Combine(_settings.Mo2ModsDirectory, _lastExport.ModName);
        var overwrite = false;
        if (Directory.Exists(target))
        {
            if (MessageBox.Show($"MO2 中已存在同名 Mod：\n{target}\n\n是否覆盖？", "安装到 MO2", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            overwrite = true;
        }
        try
        {
            var installed = _pipeline.InstallToMo2(_lastExport, _settings.Mo2ModsDirectory, overwrite);
            ExportBannerDetail.Text = $"已安装到 MO2：{installed}";
            ShowToast("已安装到 MO2：" + installed, ToastKind.Success);
        }
        catch (Exception ex)
        {
            ShowToast("安装到 MO2 失败：" + ex.Message, ToastKind.Error);
        }
    }

    private static void OpenInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch { }
    }

    // =====================================================================
    // Results grid / filter / detail
    // =====================================================================
    private bool FilterItem(object obj)
    {
        if (obj is not TranslationItem item) return false;
        var pass = _filter switch
        {
            "dict" => item.Source == TranslationSource.Dictionary,
            "model" => item.Source == TranslationSource.Model,
            "skipped" => item.Source == TranslationSource.NoText,
            "issue" => item.HasIssue,
            _ => true,
        };
        if (!pass) return false;
        if (_search.Length == 0) return true;
        return item.Original.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || (item.Translation?.Contains(_search, StringComparison.OrdinalIgnoreCase) ?? false)
            || item.TypeKey.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || item.FormId.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || (item.EditorId?.Contains(_search, StringComparison.OrdinalIgnoreCase) ?? false)
            || item.StateLabel.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || item.SourceLabel.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not RadioButton rb || rb.IsChecked != true) return;
        _filter = rb.Tag as string ?? "all";
        RefreshResultsFilter();
    }

    private void ResetResultFilters()
    {
        _filter = "all";
        _search = string.Empty;
        if (ResultsSearchBox != null) ResultsSearchBox.Text = string.Empty;
        if (FilterAll != null) FilterAll.IsChecked = true;
        if (ResultsSearchHint != null) ResultsSearchHint.Visibility = Visibility.Visible;
    }

    private void RefreshResultsFilter()
    {
        if (!_ready || _itemsView == null) return;
        _itemsView.Refresh();
        var empty = _itemsView.IsEmpty;
        NoResultsText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (ResultsGrid.SelectedItem is not TranslationItem selected || !_itemsView.Contains(selected))
        {
            ResultsGrid.SelectedItem = null;
            _selectedItem = null;
            DetailPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ResultsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ResultsSearchHint == null) return;
        ResultsSearchHint.Visibility = string.IsNullOrEmpty(ResultsSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _search = ResultsSearchBox.Text.Trim();
        RefreshResultsFilter();
    }

    private void ResultsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        if (ResultsGrid.SelectedItem is TranslationItem item)
        {
            ShowDetail(item);
        }
        else if (_selectedItem != null)
        {
            _selectedItem = null;
            DetailPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ResultsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsGrid.SelectedItem is TranslationItem item)
        {
            ShowDetail(item);
            DetailTranslationBox.Focus();
        }
    }

    private void ShowDetail(TranslationItem item)
    {
        _selectedItem = item;
        _detailLoading = true;
        DetailTypeText.Text = item.TypeKey;
        DetailIndexText.Text = item.IsMcm
            ? $"line {(item.McmLineIndex.HasValue ? (item.McmLineIndex.Value + 1).ToString(CultureInfo.InvariantCulture) : "—")}"
            : $"index {(item.Index.HasValue ? item.Index.Value.ToString(CultureInfo.InvariantCulture) : "—")}";
        DetailEditorText.Text = item.IsMcm ? $"KEY {item.EditorIdDisplay}" : $"EDID {item.EditorIdDisplay}";
        DetailFormIdText.Text = item.IsMcm ? (item.McmRelativePath ?? item.FormId) : item.FormId;
        DetailOriginText.Text = item.OriginDetail;
        DetailOriginalBox.Text = item.Original;
        DetailTranslationBox.Text = item.Translation ?? string.Empty;
        DetailGlossaryText.Text = "术语提示：" + item.GlossarySummary;
        DetailGlossaryText.ToolTip = item.Glossary.Count == 0 ? null : string.Join("\n", item.Glossary.Select(g => $"{g.Source} → {g.Target}（{g.SourceName}）"));
        UpdateDetailMessage(item);
        DetailPanel.Visibility = Visibility.Visible;
        _detailLoading = false;
    }

    private void UpdateDetailMessage(TranslationItem item)
    {
        if (item.Source == TranslationSource.Pending && item.State == TranslationState.Pending)
        {
            DetailMessageText.Visibility = Visibility.Visible;
            DetailMessageText.Foreground = BrushHelper.Get("Info");
            DetailMessageText.Text = "等待本地模型翻译。未命中和光词典的文本会携带术语表发送给本地模型。";
        }
        else if (item.HasIssue)
        {
            DetailMessageText.Visibility = Visibility.Visible;
            var isError = item.State == TranslationState.Error || !string.IsNullOrEmpty(item.Error);
            DetailMessageText.Foreground = isError ? BrushHelper.Get("Danger") : BrushHelper.Get("Warning");
            DetailMessageText.Text = item.MessageSummary;
        }
        else if (item.Source == TranslationSource.NoText)
        {
            DetailMessageText.Visibility = Visibility.Visible;
            DetailMessageText.Foreground = BrushHelper.Get("TextMuted");
            DetailMessageText.Text = item.OriginDetail;
        }
        else
        {
            DetailMessageText.Visibility = Visibility.Visible;
            DetailMessageText.Foreground = BrushHelper.Get("Success");
            DetailMessageText.Text = "译文完整，未发现占位符 / 换行结构问题。";
        }
    }

    private void DetailTranslationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_detailLoading || _selectedItem == null) return;
        // Nothing to compute; the save button applies edits explicitly.
    }

    private void DetailRevert_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedItem == null) return;
        _detailLoading = true;
        DetailTranslationBox.Text = _selectedItem.Translation ?? string.Empty;
        _detailLoading = false;
    }

    private void DetailClose_Click(object sender, RoutedEventArgs e)
    {
        DetailPanel.Visibility = Visibility.Collapsed;
        _selectedItem = null;
        ResultsGrid.SelectedItem = null;
    }

    private void DetailSave_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在运行任务，请等待完成后再修订译文。", ToastKind.Warning); return; }
        var item = _selectedItem;
        if (item == null) return;
        var text = TextUtil.NormalizeNewlines(DetailTranslationBox.Text).Trim();
        if (text.Length == 0)
        {
            ShowToast("译文不能为空。可填写译文，或点击「还原」恢复原值。", ToastKind.Warning);
            return;
        }
        if (item.IsMcm && text.Contains('\n'))
        {
            ShowToast("MCM/Interface 译文必须是单行文本，换行请保留字面量 \\n。", ToastKind.Warning);
            return;
        }
        item.Translation = text;
        item.Source = TranslationSource.Manual;
        item.TranslatorLabel = null;
        item.MatchDetail = "人工校对";
        item.Error = null;
        TranslationChecks.FinalizeItem(item, _settings.StrictTokens);
        if (_pluginPath != null && _plugin != null && item.State != TranslationState.Error && !string.IsNullOrWhiteSpace(item.Original))
        {
            try
            {
                var addIfMissing = TranslationMemoryService.IsNameFieldType(item.TypeKey) && _termbase.Index.Lookup(item.Original) == null;
                if (_translationMemory.UpdateFromManualEdit(TranslationMemoryService.ScopeKey(_pluginPath), _pluginPath, _plugin.Sha256, item.Original, text, addIfMissing))
                    ShowPluginCard(_plugin, extracted: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        _lastResult = null;
        _lastExport = null;
        _needsReexport = true;
        RefreshCountsUi();
        UpdateDetailMessage(item);
        var counts = TranslationChecks.Count(_items);
        var incomplete = counts.Pending > 0 || counts.Errors > 0;
        if (incomplete)
        {
            _runMode = RunMode.Continue;
            SetStep(2, StepState.Error, $"{counts.Errors} 条失败 · 待处理 {counts.Pending} 条");
            SetStep(3, StepState.Error, "仍有未完成条目");
            ShowExportPendingBanner("尚未完成", "仍有未完成或校验失败的条目。请先点击「继续翻译」重试，或逐条修订后再导出。", warning: true, error: false);
            RunStatusText.Text = "仍有未完成条目";
        }
        else
        {
            _runMode = RunMode.Completed;
            SetStep(2, StepState.Done, counts.ModelItems > 0 ? $"模型翻译 {counts.ModelItems} 条 · 人工 {counts.Manual} 条" : "人工翻译");
            SetStep(3, StepState.Done, "译文已修订 · 等待重新校验并导出");
            ShowExportPendingBanner("译文已人工修订", "当前导出包尚未包含最新修改。点击「校验并重新导出」更新 MO2 Mod（会重新检查 JSON 规范与占位符/换行提示）。", warning: true, error: false);
            RunStatusText.Text = "译文已保存，点击「校验并重新导出」更新汉化包";
        }
        UpdateActionButtons();
        ShowToast(item.Warnings.Count > 0 ? "译文已保存，但有需复核提示，请查看详情。" : "译文已保存。", item.Warnings.Count > 0 ? ToastKind.Warning : ToastKind.Success);
    }

    // =====================================================================
    // Termbase page
    // =====================================================================
    private void RefreshTermbaseUi()
    {
        if (!_ready) return;
        var sources = _termbase.GetSources();
        TermSourcesList.ItemsSource = sources;
        SourcesEmptyText.Visibility = sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TermSourceCountText.Text = sources.Count(s => !s.IsManual).ToString(CultureInfo.InvariantCulture);
        TermUniqueCountText.Text = _termbase.UniqueTermCount.ToString("N0", CultureInfo.InvariantCulture);
        TermConflictCountText.Text = _termbase.ConflictCount.ToString("N0", CultureInfo.InvariantCulture);
        var dictionaryCount = sources.Count(s => !s.IsManual);
        if (dictionaryCount == 0) _termImportTouched = false;
        if (!_termImportTouched)
        {
            if (dictionaryCount > 0)
            {
                TermImportStatusText.Foreground = BrushHelper.Get("Success");
                TermImportStatusText.Text = $"已载入本地术语库：{dictionaryCount} 个词典、{_termbase.UniqueTermCount:N0} 条有效术语";
            }
            else
            {
                TermImportStatusText.Foreground = BrushHelper.Get("TextSecondary");
                TermImportStatusText.Text = "等待导入和光词典";
            }
            TermImportStatusText.ToolTip = null;
        }
        RefreshTermRows();
        RefreshConfigStrip();
        UpdateTermbaseDeleteButtons();
    }

    private void RefreshTermRows()
    {
        var rows = _termbase.Search(TermSearchBox.Text, 500);
        TermGrid.ItemsSource = rows;
        TermGridEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TermResultInfoText.Text = _termbase.UniqueTermCount > rows.Count
            ? $"显示 {rows.Count:N0} 条 / 共 {_termbase.UniqueTermCount:N0} 条（最多显示前 500 条）"
            : $"共 {rows.Count:N0} 条";
        DeleteManualTermButton.IsEnabled = false;
    }

    private void MarkTermbaseChanged()
    {
        RefreshConfigStrip();
        if (_isRunning) return;
        if (_items.Count > 0 && _runMode != RunMode.Fresh)
        {
            _runMode = RunMode.Fresh;
            _needsReexport = true;
            UpdateActionButtons();
            RunStatusText.Text = "术语库已更新，点击「重新开始汉化」以应用新词典";
            ShowToast("术语库已更新。点击「重新开始汉化」将重新提取并匹配新词典。", ToastKind.Info);
        }
    }

    private void TermSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (TermSearchHint == null) return;
        TermSearchHint.Visibility = string.IsNullOrEmpty(TermSearchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (_ready) RefreshTermRows();
    }

    private async void ImportDictionary_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        if (_isImportingDictionaries) return;
        var dialog = new OpenFileDialog
        {
            Title = "导入和光汉化词典（可多选文件）",
            Filter = "和光词典 / 通用词典 (*.eet;*.sst;*.txt;*.xml;*.csv;*.tsv;*.json)|*.eet;*.sst;*.txt;*.xml;*.csv;*.tsv;*.json|ESP-ESM Translator EET (*.eet;*.xml)|*.eet;*.xml|xTranslator SST (*.sst;*.txt)|*.sst;*.txt|表格 / JSON (*.csv;*.tsv;*.json)|*.csv;*.tsv;*.json|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true) await ImportDictionaryPathsAsync(dialog.FileNames);
    }

    private async void ImportDictionaryFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        if (_isImportingDictionaries) return;
        var dialog = new OpenFolderDialog
        {
            Title = "选择词典文件夹（递归导入其中全部词典）",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        var folders = dialog.FolderNames;
        if (folders == null || folders.Length == 0)
        {
            if (string.IsNullOrWhiteSpace(dialog.FolderName)) return;
            folders = new[] { dialog.FolderName };
        }
        await ImportDictionaryPathsAsync(folders);
    }

    /// <summary>Shared import pipeline for file picker, folder picker and Explorer drag-and-drop.</summary>
    private async Task ImportDictionaryPathsAsync(IEnumerable<string> paths)
    {
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        if (_isImportingDictionaries) { ShowToast("正在导入词典，请稍候。", ToastKind.Info); return; }
        var inputs = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim().Trim('"')).Where(p => p.Length > 0).ToArray();
        if (inputs.Length == 0) return;

        _isImportingDictionaries = true;
        ImportDictionaryButton.IsEnabled = false;
        ImportDictionaryFolderButton.IsEnabled = false;
        UpdateTermbaseDeleteButtons();
        _termImportTouched = true;
        try
        {
            TermImportStatusText.Foreground = BrushHelper.Get("GoldSoft");
            TermImportStatusText.Text = "正在扫描拖入 / 选择的文件与文件夹…";
            var scan = await Task.Run(() => DictionaryFolderScanner.Expand(inputs));
            if (scan.Files.Count == 0)
            {
                var emptyMsg = "未找到可导入的词典文件"
                    + (scan.IgnoredFiles > 0 ? $"（已忽略 {scan.IgnoredFiles} 个非词典文件）" : "")
                    + (scan.MissingPaths > 0 ? $"；{scan.MissingPaths} 个路径不存在" : "");
                TermImportStatusText.Foreground = BrushHelper.Get("Warning");
                TermImportStatusText.Text = emptyMsg;
                TermImportStatusText.ToolTip = scan.Warnings.Count == 0 ? null : string.Join("\n", scan.Warnings);
                ShowToast("未找到可导入的词典文件。文件夹内支持 .eet / .sst / .txt / .xml / .csv / .tsv / .json，或带 EET_/SSU 文件头的无扩展名词典。", ToastKind.Warning);
                return;
            }

            var baseDir = inputs.FirstOrDefault(Directory.Exists) ?? Path.GetDirectoryName(scan.Files[0]) ?? string.Empty;
            var explicitFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var input in inputs.Where(File.Exists))
            {
                try { explicitFiles.Add(Path.GetFullPath(input)); } catch { }
            }
            var ok = new List<string>();
            var errors = new List<string>();
            var ignoredByContent = new List<string>();
            var totalAccepted = 0;
            var index = 0;
            foreach (var file in scan.Files)
            {
                index++;
                var label = Path.GetFileName(file);
                if (!string.IsNullOrEmpty(baseDir))
                {
                    var rel = Path.GetRelativePath(baseDir, file);
                    if (!rel.StartsWith("..", StringComparison.Ordinal) && rel.Length <= 64) label = rel;
                }
                TermImportStatusText.Foreground = BrushHelper.Get("GoldSoft");
                TermImportStatusText.Text = $"正在导入 {index}/{scan.Files.Count}：{label}…";
                try
                {
                    var result = await _termbase.ImportAsync(file);
                    totalAccepted += result.Accepted;
                    ok.Add($"{label}：{result.Accepted:N0} 条（{result.Format}，跳过 {result.Skipped:N0} 条）");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Files discovered inside folders may be notes/JSON/XML that are not dictionaries at all;
                    // treat format-level failures there as ignored files instead of noisy errors. Explicitly
                    // selected/dropped files and real I/O errors are still reported as failures.
                    var looksLikeFormatFailure = ex is InvalidDataException or JsonException or System.Xml.XmlException;
                    if (looksLikeFormatFailure && !explicitFiles.Contains(file))
                        ignoredByContent.Add($"{label}：{ex.Message}");
                    else
                        errors.Add($"{label}：{ex.Message}");
                }
            }

            RefreshTermbaseUi();
            if (ok.Count > 0) MarkTermbaseChanged();
            var ignoredTotal = scan.IgnoredFiles + ignoredByContent.Count;
            var summary = new StringBuilder();
            if (ok.Count > 0) summary.Append("已导入 " + ok.Count + " 个词典，共 " + totalAccepted.ToString("N0") + " 条术语");
            if (ignoredTotal > 0) summary.Append((summary.Length > 0 ? "；" : "") + "忽略 " + ignoredTotal + " 个非词典文件");
            if (scan.MissingPaths > 0) summary.Append((summary.Length > 0 ? "；" : "") + scan.MissingPaths + " 个路径不存在");
            if (errors.Count > 0) summary.Append((summary.Length > 0 ? "；" : "") + "失败 " + errors.Count + " 个");
            TermImportStatusText.Foreground = errors.Count > 0 && ok.Count == 0
                ? BrushHelper.Get("Danger")
                : (errors.Count > 0 || scan.MissingPaths > 0 ? BrushHelper.Get("Warning") : BrushHelper.Get("Success"));
            TermImportStatusText.Text = summary.ToString();
            var tip = new List<string>();
            if (ok.Count > 0) { tip.Add("已导入："); tip.AddRange(ok); }
            if (ignoredTotal > 0) tip.Add($"已忽略 {ignoredTotal} 个非词典文件（不支持的后缀且无 EET_/SSU 文件头、空文件，或内容不是有效词典）");
            tip.AddRange(ignoredByContent.Select(x => "忽略：" + x));
            tip.AddRange(scan.Warnings);
            if (errors.Count > 0) { tip.Add("失败："); tip.AddRange(errors); }
            TermImportStatusText.ToolTip = string.Join("\n", tip);

            if (errors.Count > 0)
            {
                ShowToast((ok.Count > 0 ? "导入完成，但有失败项：" : "导入失败：") + errors[0], ok.Count > 0 ? ToastKind.Warning : ToastKind.Error);
            }
            else
            {
                var ignoredPart = ignoredTotal > 0 ? $"，忽略 {ignoredTotal} 个非词典文件" : "";
                var missingPart = scan.MissingPaths > 0 ? $"，{scan.MissingPaths} 个路径不存在" : "";
                ShowToast($"已导入 {ok.Count} 个词典、{totalAccepted:N0} 条词条{ignoredPart}{missingPart}；术语库现有 {_termbase.UniqueTermCount:N0} 条有效术语。", ToastKind.Success);
            }
        }
        finally
        {
            _isImportingDictionaries = false;
            UpdateActionButtons();
        }
    }

    private static bool TryTagId(object sender, out string id)
    {
        id = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
        return id.Length > 0;
    }

    private async void SourceEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (!TryTagId(sender, out var id) || sender is not CheckBox cb) return;
        if (_isRunning) { RefreshTermbaseUi(); ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        await _termbase.SetSourceEnabledAsync(id, cb.IsChecked == true);
        RefreshTermbaseUi();
        MarkTermbaseChanged();
    }

    private async void SourceUp_Click(object sender, RoutedEventArgs e)
    {
        if (!TryTagId(sender, out var id)) return;
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        await _termbase.MoveSourceAsync(id, -1);
        RefreshTermbaseUi();
        MarkTermbaseChanged();
    }

    private async void SourceDown_Click(object sender, RoutedEventArgs e)
    {
        if (!TryTagId(sender, out var id)) return;
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        await _termbase.MoveSourceAsync(id, +1);
        RefreshTermbaseUi();
        MarkTermbaseChanged();
    }

    private async void SourceDelete_Click(object sender, RoutedEventArgs e)
    {
        if (!TryTagId(sender, out var id)) return;
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        var src = _termbase.GetSources().FirstOrDefault(s => s.Id == id);
        if (src == null) return;
        if (MessageBox.Show($"确定删除词典「{src.Name}」吗？\n将从术语库移除其 {src.TermCount:N0} 条术语。", "删除词典", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await _termbase.RemoveSourceAsync(id);
        RefreshTermbaseUi();
        MarkTermbaseChanged();
        ShowToast("已删除词典：" + src.Name, ToastKind.Info);
    }

    private void ManualBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ManualSourceHint == null) return;
        ManualSourceHint.Visibility = string.IsNullOrEmpty(ManualSourceBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        ManualTargetHint.Visibility = string.IsNullOrEmpty(ManualTargetBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AddManualTerm_Click(object sender, RoutedEventArgs e)
    {
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        var s = ManualSourceBox.Text.Trim();
        var t = ManualTargetBox.Text.Trim();
        if (s.Length == 0 || t.Length == 0) { ShowToast("请同时填写英文原文与中文译名。", ToastKind.Warning); return; }
        try
        {
            await _termbase.AddManualTermAsync(s, t);
            ManualSourceBox.Text = string.Empty;
            ManualTargetBox.Text = string.Empty;
            RefreshTermbaseUi();
            MarkTermbaseChanged();
            ShowToast($"手动术语已保存：{s} → {t}（最高优先）", ToastKind.Success);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            ShowToast("保存手动术语失败：" + ex.Message, ToastKind.Error);
        }
    }

    private void TermGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        DeleteManualTermButton.IsEnabled = TermGrid.SelectedItem is TermSearchRow { IsManual: true };
    }

    private async void DeleteManualTerm_Click(object sender, RoutedEventArgs e)
    {
        if (TermGrid.SelectedItem is not TermSearchRow { IsManual: true } row) return;
        if (_isRunning) { ShowToast("正在汉化，暂时不能修改术语库。", ToastKind.Warning); return; }
        await _termbase.RemoveManualTermAsync(row.Source);
        RefreshTermbaseUi();
        MarkTermbaseChanged();
        ShowToast($"已删除手动术语：{row.Source}。若词典中存在同词条，将回退使用词典译名。", ToastKind.Info);
    }

    // =====================================================================
    // Guide
    // =====================================================================
    private void PopulateGuideTypes()
    {
        GuideTypesHeader.Text = $"支持的 DSD 字段（{DsdSchema.SupportedTypes.Count} 类）";
        GuideTypesList.ItemsSource = DsdSchema.SupportedTypes.Select(t => new { Type = t, Desc = DsdSchema.Describe(t) }).ToList();
    }
}
