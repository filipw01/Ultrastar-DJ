using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UltrastarDJ.App.Localization;
using UltrastarDJ.App.Services;
using UltrastarDJ.Core.Players;

namespace UltrastarDJ.App.ViewModels;

/// <summary>
/// The DJ mic: on/off and volume under the preview player, mic choice with gain, gate and Test in Audio Input. One
/// instance for both (same window), so both show the same state. Test is the same switch, but a mic switched on by Test
/// goes off with the panel (<see cref="StopTest"/>); one already on from the DJ window stays on.
/// </summary>
public sealed partial class DjMicViewModel : ViewModelBase
{
    private readonly DjMicService _mic;
    private readonly DispatcherTimer _meterTimer;
    private bool _loading;
    private bool _onByTest;

    [ObservableProperty] private MicOption? _selectedMic;
    [ObservableProperty] private double _inputGainDb;
    [ObservableProperty] private double _gateDb;
    [ObservableProperty] private double _volume;
    [ObservableProperty] private double _level;
    [ObservableProperty] private bool _isGated;

    public DjMicViewModel(DjMicService mic)
    {
        _mic = mic;
        _inputGainDb = InputGainScale.ToDb(mic.Config.InputGain);
        _gateDb = ToDb(mic.Config.Threshold);
        _volume = mic.Config.Volume;
        _mic.Changed += OnServiceChanged;
        _meterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => PollMeter());
    }

    public bool HasMic => _mic.Config.Mic is not null;
    public bool IsOn => _mic.IsOn;
    public bool IsConnecting => _mic.IsConnecting;
    public bool CanToggle => _mic.CanTurnOn || _mic.IsOn || _mic.IsConnecting;

    /// <summary>What reaches the speaker: the gated signal × volume.</summary>
    public double VolumeLevel => IsGated ? 0 : Level * Volume;
    public string GainText => $"{InputGainScale.Snap(InputGainDb):+0.#;-0.#;0} dB";
    public string GateText => $"{GateDb:F0} dB";
    public string Glyph => IsOn ? "mic" : "mic_off";

    public string ToggleTip => !HasMic ? L.T("dj_mic.choose_first")
        : IsConnecting ? L.T("dj_mic.connecting")
        : !CanToggle ? L.T("dj_mic.off_during_song")
        : L.T(IsOn ? "dj_mic.switch_off_tip" : "dj_mic.switch_on_tip");

    /// <summary>Audio Input's Test: why it is disabled, else what it does (as a player card's Test).</summary>
    public string TestTip => HasMic && CanToggle && !IsConnecting ? L.T("dj_mic.test_tip") : ToggleTip;

    /// <summary>Every input (also one a player sings on: the two are never open together).</summary>
    public ObservableCollection<MicOption> MicOptions { get; } = [];

    public void RebuildOptions(IEnumerable<MicOption> options)
    {
        _loading = true;
        MicOptions.Clear();
        foreach (MicOption o in options)
        {
            MicOptions.Add(o with { UsedBy = null });
        }

        MicOption? match = MicOptions.FirstOrDefault(o => Equals(o.Binding, _mic.Config.Mic));
        if (match is null && _mic.Config.Mic is { } mic)
        {
            match = new MicOption(L.F("audio_input.not_connected", mic.DeviceId, mic.Channel), mic);
            MicOptions.Add(match);
        }

        SelectedMic = match ?? MicOptions.FirstOrDefault();
        _loading = false;
    }

    [RelayCommand]
    private Task Toggle()
    {
        _onByTest = false;
        return _mic.ToggleAsync();
    }

    /// <summary>Audio Input's Test / Stop.</summary>
    [RelayCommand]
    private Task Test()
    {
        _onByTest = !IsOn && !IsConnecting;
        return _mic.ToggleAsync();
    }

    /// <summary>The Audio Input panel closed: a mic it switched on goes off.</summary>
    public void StopTest()
    {
        if (_onByTest)
        {
            _onByTest = false;
            _mic.TurnOff();
        }
    }

    partial void OnSelectedMicChanged(MicOption? value)
    {
        if (!_loading && value is not null)
        {
            _mic.Update(c => c with { Mic = value.Binding });
        }
    }

    partial void OnInputGainDbChanged(double value)
    {
        OnPropertyChanged(nameof(GainText));
        if (!_loading)
        {
            _mic.Update(c => c with { InputGain = Math.Round(InputGainScale.ToGain(InputGainScale.Snap(value)), 4) });
        }
    }

    partial void OnGateDbChanged(double value)
    {
        OnPropertyChanged(nameof(GateText));
        if (!_loading)
        {
            _mic.Update(c => c with { Threshold = Math.Pow(10, Math.Round(value) / 20) });
        }
    }

    partial void OnVolumeChanged(double value)
    {
        OnPropertyChanged(nameof(VolumeLevel));
        if (!_loading)
        {
            _mic.Update(c => c with { Volume = Math.Round(value, 2) });
        }
    }

    partial void OnLevelChanged(double value) => OnPropertyChanged(nameof(VolumeLevel));
    partial void OnIsGatedChanged(bool value) => OnPropertyChanged(nameof(VolumeLevel));

    private void OnServiceChanged()
    {
        if (_mic.IsOn)
        {
            _meterTimer.Start();
        }
        else
        {
            _meterTimer.Stop();
            Level = 0;
            IsGated = false;
        }

        OnPropertyChanged(nameof(HasMic));
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(CanToggle));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(ToggleTip));
        OnPropertyChanged(nameof(TestTip));
    }

    private void PollMeter()
    {
        Level = _mic.Level;
        IsGated = _mic.IsGated;
    }

    private static double ToDb(double linear)
        => Math.Clamp(linear <= 0 ? PlayerCardViewModel.GateMinDb : 20 * Math.Log10(linear), PlayerCardViewModel.GateMinDb, PlayerCardViewModel.GateMaxDb);
}
