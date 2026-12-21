using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.Wave;

namespace Vmic;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private Library library = new();
    private ApoTransport? observer;
    private MicrophoneMonitor? monitor;
    private HwndSource? source;
    private GlobalSoundHotkeys? hotkeys;
    private long previousHeartbeat;
    private long lastActive;
    private CancellationTokenSource? playback;
    private Task? playing;
    private Sound? activeSound;
    private volatile int gain = 70;
    private volatile int activeSoundGain = 100;
    private volatile int compensationStrength;
    private bool volumeSavePending;
    private bool ready;
    private bool importing;
    private string? importCategory;
    private bool closing;
    private bool probing;
    private bool configuring;
    private bool editingSound;
    private bool renaming;
    private string? selectedCategory;

    public MainWindow()
    {
        InitializeComponent();
        soundContextMenu = SoundsList.ContextMenu;
        VolumeSliderDrag.Attach(VolumeSlider);
        VolumeSliderDrag.Attach(CompensationSlider);
        try { library = Library.Load(); }
        catch (Exception ex) { ShowError("读取音效库失败。 " + ex.Message); }

        VolumeSlider.Value = Math.Clamp(library.Volume, 0, 100);
        gain = (int)VolumeSlider.Value;
        VolumeText.Text = $"{gain}%";
        CompensationToggle.IsChecked = library.CompensationEnabled;
        CompensationSlider.Value = Math.Clamp(library.CompensationStrength, 0, 100);
        UpdateCompensation();
        ready = true;
        RefreshMicrophones(library.Microphone);
        RefreshLibrary();
        timer.Tick += (_, _) =>
        {
            UpdateConnection();
            if (!VolumeSlider.IsMouseCaptured && !CompensationSlider.IsMouseCaptured)
                SavePendingVolume();
        };
        timer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        source = PresentationSource.FromVisual(this) as HwndSource;
        if (source is not null)
        {
            hotkeys = new GlobalSoundHotkeys(source.Handle);
            source.AddHook(HotkeyMessage);
            RegisterSoundShortcuts();
            RefreshLibrary();
        }
    }

    private Microphone? Selected => MicPicker.SelectedItem as Microphone;

    private void RefreshMicrophones(Guid? preferred)
    {
        try
        {
            var microphones = AudioDevices.Microphones();
            MicPicker.ItemsSource = microphones;
            MicPicker.SelectedItem = microphones.FirstOrDefault(mic => mic.Endpoint == preferred)
                ?? microphones.FirstOrDefault();
        }
        catch (Exception ex) { ShowError("无法读取麦克风设备。 " + ex.Message); }
        UpdateConnection();
    }

    private void OnMicrophoneChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;

        StopMonitor();
        playback?.Cancel();
        observer?.Dispose();
        observer = null;
        previousHeartbeat = 0;
        lastActive = 0;
        library.Microphone = Selected?.Endpoint;
        Save();
        UpdateConnection();
    }

    private void OnMonitorToggle(object sender, RoutedEventArgs e)
    {
        if (MonitorToggle.IsChecked != true || Selected is not { } microphone)
        {
            StopMonitor();
            return;
        }

        try
        {
            monitor = new MicrophoneMonitor(microphone);
            monitor.Stopped += OnMonitorStopped;
            monitor.Start();
        }
        catch (Exception ex)
        {
            StopMonitor();
            ShowError("无法启动麦克风监听。 " + ex.Message);
        }
    }

    private void OnMonitorStopped(object? sender, StoppedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (sender != monitor) return;
            StopMonitor();
            if (e.Exception is { } error)
                ShowError("麦克风监听已停止。 " + error.Message);
        });
    }

    private void StopMonitor()
    {
        MonitorToggle.IsChecked = false;
        if (monitor is null) return;

        monitor.Stopped -= OnMonitorStopped;
        monitor.Dispose();
        monitor = null;
    }

    private bool IsApoActive => lastActive > 0 && Environment.TickCount64 - lastActive < 1100;

    private void UpdateConnection()
    {
        MonitorToggle.IsEnabled = Selected is not null && !configuring;
        if (Selected is not { } microphone)
        {
            SetConnection("没有可用的麦克风");
            SetupButton.IsEnabled = false;
            RemoveButton.Visibility = Visibility.Collapsed;
            return;
        }

        SetupButton.IsEnabled = !configuring;
        try
        {
            observer ??= ApoTransport.TryOpen(microphone.Endpoint);
            if (observer is not null)
            {
                long heartbeat = observer.ProcessingHeartbeat;
                if (heartbeat != previousHeartbeat)
                {
                    previousHeartbeat = heartbeat;
                    lastActive = Environment.TickCount64;
                }
                else if (lastActive > 0 && Environment.TickCount64 - lastActive > 2300)
                {
                    observer.Dispose();
                    observer = null;
                    previousHeartbeat = 0;
                    lastActive = 0;
                }
            }

            bool configured = AudioDevices.IsConfigured(microphone.Endpoint);
            SetupButton.Content = configured ? "修复 APO" : "配置 APO";
            RemoveButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            RemoveButton.IsEnabled = !configuring;
            if (IsApoActive)
                SetConnection("APO 已连接", "SystemFillColorSuccessBrush");
            else if (configured && AudioDevices.EffectsAreDisabled(microphone.Endpoint))
                SetConnection("麦克风效果已关闭", "SystemFillColorCautionBrush");
            else if (configured)
                SetConnection("麦克风待用");
            else
                SetConnection("尚未配置 APO");
        }
        catch (Exception)
        {
            SetConnection("连接检测失败", "SystemFillColorCriticalBrush");
        }
    }

    private void SetConnection(string title, string brush = "TextFillColorSecondaryBrush")
    {
        ConnectionText.Text = title;
        if (!ReferenceEquals(StatusDot.Fill, TryFindResource(brush)))
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
    }

    private async void OnProbe(object sender, RoutedEventArgs e)
    {
        if (probing) return;
        RefreshMicrophones(Selected?.Endpoint);
        if (Selected is not { } microphone) return;

        probing = true;
        CheckButton.IsEnabled = false;
        try
        {
            if (!AudioDevices.IsConfigured(microphone.Endpoint) || AudioDevices.EffectsAreDisabled(microphone.Endpoint))
                return;

            using var capture = AudioDevices.OpenCapture(microphone);
            await AudioPlayback.WaitForApoAsync(microphone.Endpoint, capture, CancellationToken.None);
            if (Selected?.Endpoint == microphone.Endpoint)
                UpdateConnection();
        }
        catch (Exception ex) { ShowError("麦克风检测失败。 " + ex.Message); }
        finally
        {
            probing = false;
            CheckButton.IsEnabled = true;
        }
    }

    private async void OnSetup(object sender, RoutedEventArgs e) => await ConfigureApo(remove: false);
    private async void OnRemoveApo(object sender, RoutedEventArgs e) => await ConfigureApo(remove: true);

    private async Task ConfigureApo(bool remove)
    {
        if (Selected is not { } microphone || configuring) return;

        bool installed;
        try { installed = AudioDevices.IsConfigured(microphone.Endpoint); }
        catch (Exception ex) { ShowError("读取设备配置失败。 " + ex.Message); return; }

        var action = remove ? "移除" : installed ? "修复" : "配置";
        var operation = remove ? "Remove" : "Install";
        if (MessageBox.Show(this, $"为「{microphone.Name}」{action} VMIC APO？此操作需要管理员权限。完成后请重新打开使用这支麦克风的应用。",
                "麦克风 APO", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        string script = Path.Combine(AppContext.BaseDirectory, "Setup-Vmic.ps1");
        if (!File.Exists(script))
        {
            ShowError("此目录缺少 APO 配置脚本。");
            return;
        }

        configuring = true;
        StopMonitor();
        MonitorToggle.IsEnabled = false;
        SetupButton.IsEnabled = false;
        RemoveButton.IsEnabled = false;
        playback?.Cancel();
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"),
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -{operation} -Endpoint {microphone.Endpoint:D} -ShowResult"
            };
            using var process = Process.Start(start) ?? throw new IOException("无法启动设备配置程序。");
            await process.WaitForExitAsync();
        }
        catch (Exception ex) { ShowError($"{action}未完成。 {ex.Message}"); }
        finally
        {
            configuring = false;
            UpdateConnection();
        }
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入音频",
            Multiselect = true,
            Filter = "音频文件|*.wav;*.mp3;*.flac;*.m4a;*.aac;*.wma;*.aiff;*.ogg;*.opus|所有文件|*.*"
        };
        if (dialog.ShowDialog(this) == true)
            Import(dialog.FileNames);
    }

    private async void Import(string[] paths)
    {
        if (importing) return;
        importing = true;
        ImportButton.IsEnabled = false;
        var alreadyImported = library.Sounds.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        importCategory = selectedCategory;
        try
        {
            var result = await Task.Run(() =>
            {
                var additions = new List<Sound>();
                var errors = new List<string>();
                foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (alreadyImported.Contains(path)) continue;
                    try { additions.Add(Library.Inspect(path)); }
                    catch (Exception ex) { errors.Add(Path.GetFileName(path) + " · " + ex.Message); }
                }
                return (additions, errors);
            });
            // The target may be deleted while the files are being decoded.
            string? destination = importCategory is not null && library.CategoryNames().Any(name => SameCategory(name, importCategory))
                ? importCategory : null;
            library.Sounds.AddRange(result.additions.Select(sound => sound with { Category = destination }));
            RefreshLibrary();
            if (Save() && result.errors.Count > 0)
                ShowError(string.Join(Environment.NewLine, result.errors));
        }
        finally
        {
            importing = false;
            importCategory = null;
            ImportButton.IsEnabled = true;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            Import(paths);
    }

    private void OnLibraryMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var list = (ListBox)sender;
        if (list == SoundsList && list.SelectionMode == SelectionMode.Multiple)
        {
            if (list.SelectedItems.Count == 0)
                e.Handled = true;
            else
                list.ContextMenu.DataContext = library.CategoryNames().Any(name => !SameCategory(name, selectedCategory));
            return;
        }

        object? row = GetLibraryRow(list, e.OriginalSource)?.DataContext;
        if (row is null && e.CursorLeft < 0 && e.CursorTop < 0)
            row = list.SelectedItem;

        list.ContextMenu.DataContext = row is SoundRow soundRow ? soundRow.Sound : row;
        if (row is null)
            e.Handled = true;
        else if (list.SelectionMode == SelectionMode.Single)
            list.SelectedItem = row;
    }

    private void OnLibraryMenuRightClick(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private string? RequestName(string title, string current, Func<string, bool> available)
    {
        renaming = true;
        hotkeys?.Clear();
        try
        {
            var dialog = new RenameWindow(title, current, name => name.Length > 0 && name != current && available(name))
            {
                Owner = this
            };
            return dialog.ShowDialog() == true ? dialog.NewName : null;
        }
        finally
        {
            renaming = false;
            RegisterSoundShortcuts();
        }
    }

    private void OnRenameSound(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Sound sound } ||
            RequestName("重命名音频", sound.Name, _ => true) is not { } name)
            return;

        int index = library.Sounds.IndexOf(sound);
        if (index < 0)
            return;

        Sound updated = sound with { Name = name };
        library.Sounds[index] = updated;
        if (SaveError() is { } error)
        {
            library.Sounds[index] = sound;
            ShowError(error);
            return;
        }

        if (activeSound == sound)
        {
            activeSound = updated;
            PlaybackName.Text = name;
        }
        RefreshLibrary();
    }

    private void OnRenameCategory(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: SoundCategory { CanRename: true } category })
            return;

        string current = category.Name;
        string? name = RequestName("重命名分类", current, candidate => !library.CategoryNames()
            .Any(existing => !SameCategory(existing, current) && SameCategory(existing, candidate)));
        if (name is null)
            return;

        int index = library.Categories.IndexOf(current);
        var previousSounds = library.Sounds;
        library.Categories[index] = name;
        library.Sounds = previousSounds.Select(sound => SameCategory(sound.CategoryName, current)
            ? sound with { Category = name } : sound).ToList();

        bool wasDisabled = library.DisabledCategories.Remove(current);
        if (wasDisabled)
            library.DisabledCategories.Add(name);

        if (SaveError() is { } error)
        {
            library.Categories[index] = current;
            library.Sounds = previousSounds;
            if (wasDisabled)
            {
                library.DisabledCategories.Remove(name);
                library.DisabledCategories.Add(current);
            }
            ShowError(error);
            return;
        }

        if (SameCategory(importCategory, current))
            importCategory = name;
        if (activeSound is { } playingSound && SameCategory(playingSound.CategoryName, current))
            activeSound = library.Sounds.Find(sound => sound.Path == playingSound.Path);
        RefreshLibrary();
    }

    private void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready) return;
        gain = (int)e.NewValue;
        VolumeText.Text = $"{gain}%";
        library.Volume = gain;
        volumeSavePending = true;
    }

    private void UpdateCompensation()
    {
        library.CompensationEnabled = CompensationToggle.IsChecked == true;
        library.CompensationStrength = (int)CompensationSlider.Value;
        compensationStrength = library.CompensationEnabled ? library.CompensationStrength : 0;
        CompensationText.Text = $"{library.CompensationStrength}%";
    }

    private void OnCompensationToggle(object sender, RoutedEventArgs e)
    {
        UpdateCompensation();
        Save();
    }

    private void OnCompensationStrength(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready) return;
        UpdateCompensation();
        volumeSavePending = true;
    }

    private void OnVolumeDragFinished(object sender, MouseEventArgs e)
    {
        if (!((Slider)sender).IsMouseCaptured)
            SavePendingVolume();
    }

    private void SavePendingVolume()
    {
        if (!volumeSavePending)
            return;

        volumeSavePending = false;
        Save();
    }

    private void OnPreview(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SoundRow row })
            StartPlayback(row.Sound, preview: true);
    }

    private void OnInject(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SoundRow row })
            StartPlayback(row.Sound, preview: false);
    }

    private void OnEditAudio(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Sound sound }) return;

        double duration;
        int sampleRate;
        try
        {
            using var reader = new MediaFoundationReader(sound.Path);
            duration = reader.TotalTime.TotalSeconds;
            sampleRate = reader.WaveFormat.SampleRate;
            if (duration <= 0)
                throw new InvalidDataException("文件里没有可解码的音频。");
        }
        catch (Exception ex)
        {
            ShowError("无法打开音频。 " + ex.Message);
            return;
        }

        playback?.Cancel();
        editingSound = true;
        hotkeys?.Clear();
        try
        {
            var dialog = new AudioEditWindow(sound, duration, sampleRate, () => (gain * sound.Volume + 50) / 100)
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true)
                return;

            int index = library.Sounds.IndexOf(sound);
            library.Sounds[index] = sound with { Trim = dialog.Trim, Seconds = duration };
            if (SaveError() is { } error)
            {
                library.Sounds[index] = sound;
                ShowError(error);
                return;
            }
            RefreshLibrary();
        }
        finally
        {
            editingSound = false;
            RegisterSoundShortcuts();
        }
    }

    private void OnSoundShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Sound sound }) return;

        ShowSoundSetting(new SoundShortcutWindow(sound,
            shortcut => SaveSoundSettings(sound, sound with { Shortcut = shortcut }),
            shortcut => FindShortcutConflicts(sound, shortcut)));
    }

    private void OnSoundVolume(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Sound sound })
            ShowSoundSetting(new SoundVolumeWindow(sound, volume => SaveSoundSettings(sound, sound with { Volume = volume })));
    }

    private void OnSoundCategory(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Sound sound }) return;

        var categories = library.CategoryNames().ToList();
        ShowSoundSetting(new MoveSoundsWindow(categories, sound.CategoryName, category =>
        {
            string name = category.Trim();
            string? normalized = categories.FirstOrDefault(existing => SameCategory(existing, name)) ?? name;
            if (normalized.Length == 0 || SameCategory(normalized, sound.DefaultCategory))
                normalized = null;
            return SaveSoundSettings(sound, sound with { Category = normalized });
        }));
    }

    private void ShowSoundSetting(Window dialog)
    {
        editingSound = true;
        hotkeys?.Clear();
        try
        {
            dialog.Owner = this;
            dialog.ShowDialog();
        }
        finally
        {
            editingSound = false;
            RegisterSoundShortcuts();
            RefreshLibrary();
        }
    }

    private IEnumerable<Sound> FindShortcutConflicts(Sound sound, SoundShortcut shortcut) =>
        library.Sounds.Where(other => other != sound && other.Shortcut == shortcut);

    private string? SaveSoundSettings(Sound sound, Sound updated)
    {
        int index = library.Sounds.IndexOf(sound);
        if (index < 0) return "音效已不在音效库中。";

        if (updated == sound) return null;

        SoundShortcut? shortcut = updated.Shortcut;
        bool registerNow = shortcut is not null && shortcut != sound.Shortcut
                           && library.IsCategoryEnabled(updated.CategoryName)
                           && !FindShortcutConflicts(sound, shortcut).Any();
        if (registerNow)
        {
            if (hotkeys?.TryRegister(sound.Path, shortcut!) != true)
                return "Windows 无法注册这个快捷键。它可能已被系统或其他应用占用。";
        }

        library.Sounds[index] = updated;
        bool addedCategory = library.RememberCategory(updated.CategoryName);
        if (SaveError() is { } error)
        {
            library.Sounds[index] = sound;
            if (addedCategory) library.Categories.Remove(updated.CategoryName);
            if (registerNow) hotkeys?.Remove(sound.Path);
            return error;
        }

        if (activeSound == sound)
        {
            activeSound = updated;
            activeSoundGain = updated.Volume;
        }
        return null;
    }

    private int PlaybackGain() => (gain * activeSoundGain + 50) / 100;

    private async void StartPlayback(Sound sound, bool preview, double offset = 0)
    {
        var microphone = Selected;
        if (!preview && microphone is null)
        {
            ShowError("请先选择一支麦克风。");
            return;
        }

        if (!File.Exists(sound.Path))
        {
            ShowError("找不到原始音频文件。");
            return;
        }

        CancelPlaybackSeek();
        playback?.Cancel();
        var request = new CancellationTokenSource();
        playback = request;
        activeSound = null;
        var previous = playing;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        playing = completion.Task;
        try
        {
            if (previous is not null)
                await previous;
            request.Token.ThrowIfCancellationRequested();

            activeSound = library.Sounds.Find(item => item.Path == sound.Path);
            if (activeSound is null)
                return;

            activeSoundGain = Math.Clamp(activeSound.Volume, 0, 100);
            activePreview = preview;
            double length = activeSound.PlaybackSeconds;
            AudioRange? range = offset == 0 ? activeSound.Trim
                : new AudioRange((activeSound.Trim?.Start ?? 0) + offset, activeSound.Trim?.End ?? activeSound.Seconds);
            PlaybackName.Text = activeSound.Name;
            PlaybackProgress.Maximum = length;
            PlaybackTrack.Cursor = Cursors.Hand;
            playbackPosition = offset;
            DisplayPlaybackPosition(offset);
            StopButton.IsEnabled = true;
            var progress = new Progress<double>(seconds =>
            {
                if (playback != request || closing) return;
                playbackPosition = Math.Clamp(offset + seconds, 0, length);
                if (seekSound is null)
                    DisplayPlaybackPosition(playbackPosition);
            });

            if (preview)
                await AudioPlayback.PreviewAsync(sound.Path, PlaybackGain, progress, request.Token, range);
            else
            {
                if (!AudioDevices.IsConfigured(microphone!.Endpoint))
                    throw new IOException("该麦克风还未配置 VMIC APO。");
                if (AudioDevices.EffectsAreDisabled(microphone.Endpoint))
                    throw new IOException("麦克风音频增强已关闭。请先修复 APO。");

                using var capture = AudioDevices.OpenCapture(microphone);
                await AudioPlayback.WaitForApoAsync(microphone.Endpoint, capture, request.Token);
                UpdateConnection();
                await AudioPlayback.InjectAsync(microphone, sound.Path, PlaybackGain, () => compensationStrength,
                    progress, request.Token, range);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (playback == request) ShowError("播放失败。 " + ex.Message);
        }
        finally
        {
            if (playback == request)
            {
                playback = null;
                activeSound = null;
                if (seekSound is null)
                    ResetPlaybackDisplay();
            }
            request.Dispose();
            completion.SetResult();
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        CancelPlaybackSeek();
        playback?.Cancel();
        if (playback is null)
            ResetPlaybackDisplay();
    }

    private static string PlaybackClock(double seconds) =>
        TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    private static bool SameCategory(string? first, string? second) =>
        StringComparer.OrdinalIgnoreCase.Equals(first, second);

    private void OnCategoryKeyDown(object sender, KeyEventArgs e)
    {
        if (HandleMultiSelectKey(CategoryList, e))
            return;
        if (e.Key == Key.Enter && CategoryList.SelectedItem is SoundCategory category)
        {
            e.Handled = true;
            OpenCategory(category);
        }
    }

    private void OnCategoryEnabledChanged(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: SoundCategory category, IsChecked: bool enabled } checkbox &&
            !SetCategoryEnabled(category, enabled))
            checkbox.IsChecked = category.IsEnabled;
    }

    private void OnCategoryEnableLabelClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBlock { DataContext: SoundCategory category })
        {
            e.Handled = true;
            SetCategoryEnabled(category, !category.IsEnabled);
        }
    }

    private bool SetCategoryEnabled(SoundCategory category, bool enabled)
    {
        if (enabled == category.IsEnabled)
            return true;

        if (enabled)
            library.DisabledCategories.Remove(category.Name);
        else
            library.DisabledCategories.Add(category.Name);

        if (!Save())
        {
            if (enabled)
                library.DisabledCategories.Add(category.Name);
            else
                library.DisabledCategories.Remove(category.Name);
            return false;
        }

        RegisterSoundShortcuts();
        RefreshLibrary();
        if (enabled)
            ShowCategoryShortcutConflicts(category.Name);
        return true;
    }

    private void ShowCategoryShortcutConflicts(string category)
    {
        string message = string.Join(Environment.NewLine + Environment.NewLine, library.ConflictingShortcuts()
            .Where(group => group.Any(sound => SameCategory(sound.CategoryName, category)))
            .Select(group => group.Key.Caption + Environment.NewLine +
                string.Join(Environment.NewLine, group.Select(sound => $"{sound.CategoryName} · {sound.Name}"))));
        if (message.Length > 0)
            MessageBox.Show(this, message, "快捷键冲突", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OpenCategory(SoundCategory category)
    {
        CloseCategoryForm();
        selectedCategory = category.Name;
        RefreshLibrary(preserveScroll: false);
        BackToCategories.Focus();
    }

    private void OnBackToCategories(object sender, RoutedEventArgs e)
    {
        CancelMultiSelect(SoundsList);
        selectedCategory = null;
        RefreshLibrary();
        AddCategoryButton.Focus();
    }

    private void OnDeleteOpenCategory(object sender, RoutedEventArgs e)
    {
        if (selectedCategory is { } category)
            DeleteCategories([category]);
    }

    private void OnNewCategory(object sender, RoutedEventArgs e)
    {
        if (CreateCategoryForm.Visibility != Visibility.Visible)
            hotkeys?.Clear();
        CreateCategoryForm.Visibility = Visibility.Visible;
        NewCategoryName.Focus();
    }

    private void OnCancelCategory(object sender, RoutedEventArgs e)
    {
        CloseCategoryForm();
        AddCategoryButton.Focus();
    }

    private void OnCategoryNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CreateCategory();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnCancelCategory(sender, e);
        }
    }

    private void OnCreateCategory(object sender, RoutedEventArgs e) => CreateCategory();

    private bool CanCreateCategory(string name) =>
        name.Length > 0 && !library.CategoryNames().Any(existing => SameCategory(existing, name));

    private void OnCategoryNameChanged(object sender, TextChangedEventArgs e) =>
        CreateCategoryButton.IsEnabled = CanCreateCategory(((TextBox)sender).Text.Trim());

    private void CreateCategory()
    {
        string name = NewCategoryName.Text.Trim();
        if (!CanCreateCategory(name))
            return;

        library.RememberCategory(name);
        if (!Save())
        {
            library.Categories.Remove(name);
            return;
        }

        CloseCategoryForm();
        RefreshLibrary();
        if (CategoryList.Items.Cast<SoundCategory>().FirstOrDefault(category => category.Name == name) is { } created)
            CategoryList.ScrollIntoView(created);
    }

    private void CloseCategoryForm()
    {
        if (CreateCategoryForm.Visibility != Visibility.Visible)
            return;

        CreateCategoryForm.Visibility = Visibility.Collapsed;
        NewCategoryName.Clear();
        RegisterSoundShortcuts();
    }

    private void RefreshLibrary(bool preserveScroll = true)
    {
        bool insideCategory = selectedCategory is not null;
        CategoryList.Visibility = insideCategory ? Visibility.Collapsed : Visibility.Visible;
        SoundTable.Visibility = insideCategory ? Visibility.Visible : Visibility.Collapsed;
        BackToCategories.Visibility = insideCategory ? Visibility.Visible : Visibility.Collapsed;
        LibraryTitle.Text = selectedCategory ?? "音频分类";
        if (!insideCategory)
        {
            DeleteCategoryButton.Visibility = Visibility.Collapsed;
            var scroller = FindScrollViewer(CategoryList);
            double offset = scroller?.VerticalOffset ?? 0;
            var counts = library.Sounds.GroupBy(sound => sound.CategoryName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
            var conflictingCategories = library.ConflictingShortcuts().SelectMany(group => group)
                .Select(sound => sound.CategoryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var categories = library.CategoryNames()
                .Select(name => new SoundCategory(name, counts.GetValueOrDefault(name),
                    library.IsCategoryEnabled(name), conflictingCategories.Contains(name)))
                .ToList();
            SetLibraryRows(CategoryList, categories, category => category.Name);
            if (scroller is not null)
                scroller.ScrollToVerticalOffset(preserveScroll ? offset : 0);
            SoundsList.ItemsSource = null;
            LibraryCount.Text = $"{categories.Count} 个分类";
            UpdateLibraryActions();
            return;
        }

        RefreshSoundTable(preserveScroll);
    }

    private void RefreshSoundTable(bool preserveScroll)
    {
        var scroller = FindScrollViewer(SoundsList);
        double offset = scroller?.VerticalOffset ?? 0;
        var conflictingShortcuts = library.ConflictingShortcuts()
            .Select(group => group.Key).ToHashSet();
        var rows = library.Sounds.Where(sound => SameCategory(sound.CategoryName, selectedCategory))
            .Select(sound => new SoundRow(sound, library.IsCategoryEnabled(sound.CategoryName) &&
                sound.Shortcut is { } shortcut && conflictingShortcuts.Contains(shortcut)))
            .ToList();
        SetLibraryRows(SoundsList, rows, row => row.Sound.Path);
        if (scroller is not null)
            scroller.ScrollToVerticalOffset(preserveScroll ? offset : 0);
        LibraryCount.Text = $"{rows.Count} 个音效";
        UpdateLibraryActions();
    }

    private void OnSoundListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || SoundsList.View is not GridView view)
            return;

        double remaining = e.NewSize.Width - view.Columns.Skip(1).Sum(column => column.Width)
                           - SystemParameters.VerticalScrollBarWidth - 8;
        SoundNameColumn.Width = Math.Max(110, Math.Floor(remaining));
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject visual)
    {
        if (visual is ScrollViewer viewer)
            return viewer;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(visual, index)) is { } child)
                return child;
        return null;
    }

    private bool Save()
    {
        if (SaveError() is not { } error)
            return true;

        ShowError(error);
        return false;
    }

    private string? SaveError()
    {
        try { library.Save(); return null; }
        catch (Exception ex) { return "保存音效库失败。 " + ex.Message; }
    }

    private void ShowError(string message) =>
        MessageBox.Show(this, message, "VMIC", MessageBoxButton.OK, MessageBoxImage.Error);

    private void RegisterSoundShortcuts()
    {
        if (hotkeys is null || editingSound || renaming || CreateCategoryForm.Visibility == Visibility.Visible)
            return;

        hotkeys.Synchronize(library.ActiveShortcuts().Where(group => !group.Skip(1).Any()).Select(group => group.First()));
    }

    private IntPtr HotkeyMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0312 || editingSound || renaming || CreateCategoryForm.Visibility == Visibility.Visible ||
            hotkeys?.GetTarget(wParam, lParam) is not { } path)
            return IntPtr.Zero;

        handled = true;
        if (library.Sounds.Find(sound => sound.Path == path) is { } sound)
            StartPlayback(sound, preview: false);
        return IntPtr.Zero;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        StopMonitor();
        if (playing is { IsCompleted: false } pending)
        {
            e.Cancel = true;
            if (!closing)
            {
                closing = true;
                playback?.Cancel();
                _ = FinishClosing(pending);
            }
            return;
        }

        timer.Stop();
        SavePendingVolume();
        observer?.Dispose();
        hotkeys?.Dispose();
        source?.RemoveHook(HotkeyMessage);
        base.OnClosing(e);
    }

    private async Task FinishClosing(Task pending)
    {
        await pending;
        Close();
    }

}

