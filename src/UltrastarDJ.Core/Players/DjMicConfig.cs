namespace UltrastarDJ.Core.Players;

/// <summary>
/// The DJ's announcement mic: heard on the game output while no song runs (docs/03-game-engine.md "DJ mic").
/// Any input, also one a player sings on — the two are never open at the same time. Persisted; on/off is not (the
/// app always starts with it off).
/// </summary>
public sealed record DjMicConfig
{
    public MicBinding? Mic { get; init; }
    /// <summary>Input gain 0.01–10, as a player's (<see cref="InputGainScale"/>).</summary>
    public double InputGain { get; init; } = PlayerConfig.DefaultGain;
    /// <summary>Noise gate on block RMS (linear, post-gain), as a player's: keeps room noise off the speaker.</summary>
    public double Threshold { get; init; } = 0.003;
    /// <summary>Level on the speaker, 0–1.</summary>
    public double Volume { get; init; } = PlayerConfig.DefaultGain;
}
