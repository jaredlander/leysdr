// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using Leyline.Client;
using Leyline.V1;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.Graphics;
using Windows.System;
using Control = Microsoft.UI.Xaml.Controls.Control;

namespace Leyline.App;

/// <summary>The one window. It draws what <see cref="RadioSession"/> says the daemon has, and turns
/// what a person does into its commands; it keeps no radio state of its own.</summary>
public sealed partial class MainWindow : Window
{
    /// <summary>How long a control a person just moved is left alone, so the daemon's answer to the
    /// last step does not pull it back during the next.</summary>
    private static readonly TimeSpan HandsOff = TimeSpan.FromMilliseconds(600);

    private readonly RadioSession session;
    private readonly Dictionary<Control, long> touched = [];
    private readonly List<(string Element, Slider Level, CheckBox? Auto)> gains = [];
    private string gainsFor = "";
    private int refreshQueued;
    private volatile Meter? meter;
    private bool showing;
    private string? lastNotice;

    public MainWindow(RadioSession session)
    {
        this.session = session;
        InitializeComponent();
        SystemBackdrop = null;
        AppWindow.Resize(new SizeInt32(1360, 820));

        ModeBox.ItemsSource = Modes.Heard.Select(Modes.Name).ToList();
        BandList.ItemsSource = Bands.Listed;
        Wire();

        session.Changed += QueueRefresh;
        session.RowArrived += Spectrum.Add;
        session.Metered += m =>
        {
            meter = m;
            QueueRefresh();
        };
        session.Start();
        Closed += OnClosed;
        Refresh();
    }

    private void Wire()
    {
        NoticeBar.CloseButtonClick += (_, _) => session.Dismiss();
        FrequencyBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                TuneTyped();
                e.Handled = true;
            }
        };
        FrequencyBox.LostFocus += (_, _) => QueueRefresh();
        ListenButton.Click += (_, _) =>
        {
            if (session.Channel is null)
            {
                TuneTyped();
            }
            else
            {
                Run(session.StopListeningAsync());
            }
        };
        RecordButton.Click += (_, _) =>
            Run(session.Recording is null ? session.StartRecordingAsync() : session.StopRecordingAsync());
        BandList.ItemClick += (_, e) => Tune(((Band)e.ClickedItem).StartHz);
        Spectrum.TuneRequested += hz => Tune(hz);
        ModeBox.SelectionChanged += (_, _) =>
        {
            if (!showing && ModeBox.SelectedIndex >= 0)
            {
                Run(session.SetModeAsync(Modes.Heard[ModeBox.SelectedIndex]));
            }
        };
        DeviceBox.SelectionChanged += (_, _) =>
        {
            if (!showing && DeviceBox.SelectedItem is ComboBoxItem { Tag: string id })
            {
                Run(session.SelectDeviceAsync(id));
            }
        };
        SquelchSlider.ValueChanged += (_, e) => Moved(SquelchSlider, () => session.SetSquelch(e.NewValue));
        SquelchAuto.Click += (_, _) => session.MeasureSquelch();
        SquelchOff.Click += (_, _) =>
        {
            if (session.Channel is { } channel && double.IsNaN(channel.SquelchDb))
            {
                session.MeasureSquelch();
            }
            else
            {
                session.SetSquelch(double.NaN);
            }
        };
        WidthBox.ValueChanged += (_, e) =>
        {
            if (double.IsFinite(e.NewValue))
            {
                Moved(WidthBox, () => session.SetBandwidth((uint)Math.Round(e.NewValue * 1000)));
            }
        };
        VolumeSlider.ValueChanged += (_, e) => Moved(VolumeSlider, () => session.SetVolume(e.NewValue / 100));
        MuteButton.Click += (_, _) => Run(session.SetMutedAsync(!session.Muted));
        StopPlaying.Click += (_, _) => Run(session.StopPlaybackAsync());
        Pages.SelectionChanged += (_, _) => ShowPage();
        RemoteButton.Click += (_, _) => AddRemote();
        FileButton.Click += (_, _) => Run(AddFileAsync());
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        session.Changed -= QueueRefresh;
        session.RowArrived -= Spectrum.Add;
        // The daemon drops this window's channel a few seconds after its stream closes. The engine
        // stays: a watch or another client may be using it.
        _ = session.DisposeAsync().AsTask();
    }

    // What a person did.

    /// <summary>Runs something a click started. The session turns a refusal into its notice, so
    /// anything that arrives here is a defect and is shown as one.</summary>
    private async void Run(Task work)
    {
        try
        {
            await work;
        }
        catch (Exception e)
        {
            NoticeBar.Message = e.Message;
            NoticeBar.IsOpen = true;
        }
    }

    private void Moved(Control control, Action write)
    {
        if (!showing)
        {
            touched[control] = Environment.TickCount64;
            write();
        }
    }

    private bool Settled(Control control) =>
        !touched.TryGetValue(control, out var at) || Environment.TickCount64 - at > HandsOff.TotalMilliseconds;

    private void TuneTyped()
    {
        var text = FrequencyBox.Text.Length > 0 ? FrequencyBox.Text : FrequencyBox.PlaceholderText;
        if (Client.Frequency.Parse(text) is { } hz)
        {
            Tune(hz);
        }
        else
        {
            NoticeBar.Message = $"“{text}” is not a frequency. Type megahertz, such as 146.52";
            NoticeBar.IsOpen = true;
        }
    }

    private void Tune(ulong hz) => Run(TuneAsync(hz));

    private async Task TuneAsync(ulong hz)
    {
        ListenButton.Focus(FocusState.Programmatic);
        var interrupts = await session.TuneAsync(hz);
        if (interrupts.Count == 0)
        {
            return;
        }
        var ask = Dialog(
            "Move the radio?",
            $"{Client.Frequency.Text(hz)} MHz is outside what the radio hears now, and it is in use by "
            + $"{string.Join(", ", interrupts)}. Moving it interrupts them.",
            "Move the radio");
        if (await ask.ShowAsync() == ContentDialogResult.Primary)
        {
            await session.TuneAsync(hz, moveAnyway: true);
        }
    }

    private ContentDialog Dialog(string title, string text, string action) => new()
    {
        XamlRoot = Root.XamlRoot,
        RequestedTheme = ElementTheme.Dark,
        Title = title,
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
        PrimaryButtonText = action,
        CloseButtonText = "Cancel",
        DefaultButton = ContentDialogButton.Close,
    };

    private void AddRemote()
    {
        var parts = RemoteBox.Text.Trim().Split(':');
        var port = 1234u;
        if (parts[0].Length == 0 || parts.Length > 2
            || (parts.Length == 2 && !uint.TryParse(parts[1], CultureInfo.InvariantCulture, out port)))
        {
            RemoteBox.Description = "An address and a port, such as 192.168.1.20:1234";
            return;
        }
        RemoteBox.Description = null;
        AddFlyout.Hide();
        Run(session.AttachRtlTcpAsync(parts[0], port));
    }

    private async Task AddFileAsync()
    {
        var picker = new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { ".cf32", ".cu8", ".iq", ".wav" } };
        if (await picker.PickSingleFileAsync() is { } file)
        {
            AddFlyout.Hide();
            await session.AttachFileAsync(file.Path);
        }
    }

    // Recordings.

    private void ShowPage()
    {
        var recordings = Pages.SelectedItem == RecordingsPage;
        RadioPanel.Visibility = recordings ? Visibility.Collapsed : Visibility.Visible;
        RecordingsPanel.Visibility = recordings ? Visibility.Visible : Visibility.Collapsed;
        if (recordings)
        {
            Run(ListRecordingsAsync());
        }
    }

    private async Task ListRecordingsAsync()
    {
        var rows = await session.RecordingsAsync();
        RecordingList.ItemsSource = rows;
        NoRecordings.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPlay(object sender, RoutedEventArgs e) =>
        Run(session.PlayAsync(((RecordingRow)((Button)sender).Tag).Uri));

    private void OnShow(object sender, RoutedEventArgs e) => Run(ShowAsync(((RecordingRow)((Button)sender).Tag).Uri));

    private async Task ShowAsync(string uri)
    {
        if (await session.FolderAsync(uri) is { } folder)
        {
            using var explorer = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { Path.GetFullPath(folder) } });
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e) => Run(DeleteAsync((RecordingRow)((Button)sender).Tag));

    private async Task DeleteAsync(RecordingRow row)
    {
        var ask = Dialog("Delete the recording?", $"{row.Title}, {row.Detail}. Its files are removed for good.", "Delete");
        if (await ask.ShowAsync() == ContentDialogResult.Primary)
        {
            await session.DeleteRecordingAsync(row.Uri);
            await ListRecordingsAsync();
        }
    }

    // What the daemon says.

    /// <summary>Redraws the controls once, however many events came since the last time.</summary>
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref refreshQueued, 1) == 0 && !DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            Refresh();
        }))
        {
            Interlocked.Exchange(ref refreshQueued, 0);
        }
    }

    private void Refresh()
    {
        showing = true;
        try
        {
            ShowDevices();
            ShowChannel();
            ShowGains();
            ShowStatus();
        }
        finally
        {
            showing = false;
        }
    }

    private void ShowDevices()
    {
        var devices = session.Mirror.Devices.Values.ToList();
        var ids = DeviceBox.Items.Cast<ComboBoxItem>().Select(i => ((string)i.Tag, (string)i.Content));
        var now = devices.Select(d => (d.DeviceId, Name(d))).ToList();
        if (!ids.SequenceEqual(now))
        {
            DeviceBox.Items.Clear();
            foreach (var (id, name) in now)
            {
                DeviceBox.Items.Add(new ComboBoxItem { Tag = id, Content = name });
            }
        }
        DeviceBox.SelectedIndex = devices.FindIndex(d => d.DeviceId == session.Device?.DeviceId);
    }

    private static string Name(DeviceDescriptor d) => d.State switch
    {
        DeviceState.Available or DeviceState.InUse => d.Model,
        _ => d.Model + " (unavailable)",
    };

    private void ShowChannel()
    {
        var channel = session.Channel;
        var on = channel is not null;
        if (FrequencyBox.FocusState == FocusState.Unfocused && session.TunedHz is { } hz)
        {
            FrequencyBox.Text = Client.Frequency.Text(hz);
        }
        ListenButton.Content = on ? "Stop" : "Listen";
        ListenButton.IsEnabled = session.Link == LinkState.Live && session.Device is not null;
        BandList.IsEnabled = ListenButton.IsEnabled;
        foreach (var control in new Control[] { ModeBox, RecordButton, SquelchSlider, SquelchAuto, SquelchOff, WidthBox, MuteButton })
        {
            control.IsEnabled = on;
        }
        RecordButton.IsChecked = session.Recording is not null;
        RecordButton.Content = session.Recording is null ? "Record" : "Recording";
        MuteButton.IsChecked = session.Muted;
        if (Settled(VolumeSlider))
        {
            VolumeSlider.Value = Math.Round(session.Volume * 100);
        }
        Spectrum.SetChannel(session.TunedHz, channel?.BandwidthHz ?? 0);
        if (channel is null)
        {
            meter = null;
            LevelBar.Value = LevelBar.Minimum;
            LevelText.Text = "Not listening";
            return;
        }
        ModeBox.SelectedIndex = Modes.Heard.ToList().IndexOf(channel.Mode);
        if (Settled(WidthBox))
        {
            WidthBox.Value = channel.BandwidthHz / 1000.0;
        }
        var open = double.IsNaN(channel.SquelchDb);
        SquelchOff.IsChecked = open;
        SquelchSlider.Header = open ? "Squelch off"
            : channel.SquelchSource == SquelchSource.SquelchAuto ? $"Squelch {channel.SquelchDb:0} dBFS, from the noise"
            : $"Squelch {channel.SquelchDb:0} dBFS";
        if (!open && Settled(SquelchSlider))
        {
            SquelchSlider.Value = channel.SquelchDb;
        }
        if (meter is { } m && m.ChannelId == channel.ChannelId && double.IsFinite(m.PowerDbfs))
        {
            LevelBar.Value = m.PowerDbfs;
            LevelBar.Foreground = (Brush)Application.Current.Resources[m.SquelchOpen ? "Good" : "Quiet"];
            LevelText.Text = double.IsFinite(m.SnrDb)
                ? $"{m.PowerDbfs:0} dBFS, {m.SnrDb:0} dB over the noise"
                : $"{m.PowerDbfs:0} dBFS";
        }
    }

    /// <summary>One slider for each gain stage the radio lists.</summary>
    private void ShowGains()
    {
        var device = session.Capture is null ? null : session.Device;
        var key = device is null ? "" : device.DeviceId + string.Join(",", device.GainElements.Select(g => g.Name));
        if (key != gainsFor)
        {
            gainsFor = key;
            gains.Clear();
            GainPanel.Children.Clear();
            foreach (var element in device?.GainElements ?? [])
            {
                AddGain(element);
            }
        }
        foreach (var (element, level, auto) in gains)
        {
            if (session.Capture?.Gains.FirstOrDefault(g => g.Element == element) is not { } gain)
            {
                continue;
            }
            level.Header = gain.Auto ? $"{element} gain, automatic" : $"{element} gain {gain.Db:0.#} dB";
            level.IsEnabled = !gain.Auto;
            if (auto is not null)
            {
                auto.IsChecked = gain.Auto;
            }
            if (Settled(level))
            {
                level.Value = gain.Db;
            }
        }
    }

    private void AddGain(GainElement element)
    {
        var name = element.Name;
        var level = new Slider
        {
            Header = $"{name} gain",
            Minimum = element.MinDb,
            Maximum = element.MaxDb,
            StepFrequency = element.StepDb > 0 ? element.StepDb : 0.1,
        };
        level.ValueChanged += (_, e) => Moved(level, () => session.SetGain(name, e.NewValue));
        GainPanel.Children.Add(level);
        CheckBox? box = null;
        if (element.SupportsAuto)
        {
            box = new CheckBox { Content = $"Automatic {name} gain" };
            box.Click += (_, _) => session.SetGain(name, box.IsChecked == true ? null : level.Value);
            GainPanel.Children.Add(box);
        }
        gains.Add((name, level, box));
    }

    private void ShowStatus()
    {
        if (session.Notice is { } notice)
        {
            NoticeBar.Message = notice;
            NoticeBar.IsOpen = true;
        }
        else if (session.Link == LinkState.Live && NoticeBar.IsOpen && lastNotice is not null)
        {
            NoticeBar.IsOpen = false;
        }
        lastNotice = session.Notice;

        Spectrum.EmptyText = session switch
        {
            { Link: LinkState.Connecting } => "Starting the Leyline engine…",
            { Link: LinkState.Offline } => "The Leyline engine is not running. Leyline keeps trying to reach it.",
            { Device: null } => "No radio. Plug in an RTL-SDR or a HackRF, or add one with +.",
            { Capture: null } => session.Device.StateDetail is { Length: > 0 } detail
                ? detail
                : "Type a frequency, or choose a band, to listen.",
            _ => null,
        };
        StatusText.Text = string.Join("   ", new[]
        {
            session.Mirror.Daemon is { } daemon ? $"Engine {daemon.Version}" : "Engine not connected",
            session.Capture is { } capture
                ? $"{Client.Frequency.Text(capture.CenterHz)} MHz ± {capture.SampleRate / 2e6:0.##} MHz"
                : "",
            session.TunedHz is { } tuned && Bands.At(tuned) is { } band ? band.Name : "",
        }.Where(s => s.Length > 0));
        StopPlaying.Visibility = session.Playback is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
