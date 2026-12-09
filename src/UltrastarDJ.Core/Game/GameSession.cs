using UltrastarDJ.Core.Songs;
using UltrastarDJ.Core.Timing;

namespace UltrastarDJ.Core.Game;

/// <summary>A player taking part in one song.</summary>
/// <param name="PlayerId">1–4.</param>
/// <param name="TrackIndex">Which <see cref="NoteTrack"/> the player sings (0 for solo songs; duet P2 = 1;
/// <see cref="DuetVoices.BothVoices"/> = a single singer of a duet, both voices merged).</param>
/// <param name="MicDelayMs">Round-trip mic latency; the sample is matched against the beat this many ms earlier.</param>
public sealed record GamePlayer(int PlayerId, int TrackIndex, double MicDelayMs);

/// <summary>
/// One song's live scoring: owns a <see cref="PlayerScorer"/> per player and turns (clock position, current mic
/// notes) into <see cref="PitchTick"/>s. Pure: the caller supplies time and pitches, so it is fully testable.
/// </summary>
public sealed class GameSession
{
    private readonly Dictionary<int, (PlayerScorer Scorer, GamePlayer Player, NoteTrack Track)> _players = [];

    public GameSession(Song song, IReadOnlyList<GamePlayer> players, Difficulty difficulty)
    {
        ArgumentNullException.ThrowIfNull(song.Notes);
        Song = song;
        Difficulty = difficulty;
        foreach (GamePlayer p in players)
        {
            NoteTrack track = p.TrackIndex == DuetVoices.BothVoices && song.Notes.Count > 1
                ? DuetVoices.Merge(song.Notes)
                : song.Notes[Math.Clamp(p.TrackIndex, 0, song.Notes.Count - 1)];
            _players[p.PlayerId] = (new PlayerScorer(p.PlayerId, track, difficulty), p, track);
        }
    }

    public Song Song { get; }
    public Difficulty Difficulty { get; }

    /// <summary>Live display mode. DJs can change it while the song is playing.</summary>
    public PlaybackMode Mode { get; set; }

    /// <summary>Playback speed (1 = normal, 0.5 = half, to practise). The mic delay is real time: slowed down it covers
    /// less of the song.</summary>
    public double Speed { get; set; } = 1.0;
    public IEnumerable<int> PlayerIds => _players.Keys;

    public PlayerScorer Scorer(int playerId) => _players[playerId].Scorer;
    public NoteTrack TrackOf(int playerId) => _players[playerId].Track;

    /// <summary>Song beat at a game time (undelayed; what the beamer draws).</summary>
    public double BeatAt(double positionSec) => BeatMath.BeatAt(positionSec, Song.Bpm, Song.GapMs);

    /// <summary>
    /// One evaluation pass. <paramref name="midiOf"/> returns the player's current smoothed MIDI note (-1 = silence).
    /// Returns one tick per player; the caller publishes them to the beamers.
    /// </summary>
    public IReadOnlyList<PitchTick> Tick(double positionSec, Func<int, double> midiOf)
    {
        List<PitchTick> ticks = new(_players.Count);
        foreach ((PlayerScorer scorer, GamePlayer player, _) in _players.Values)
        {
            ticks.Add(scorer.Evaluate(midiOf(player.PlayerId), SungBeatAt(positionSec, player.PlayerId)));
        }

        return ticks;
    }

    /// <summary>
    /// The beat a player's mic is singing at <paramref name="positionSec"/>: the song beat minus that player's mic
    /// delay (USDX's <c>MidBeatD</c>, per player). The scorer evaluates it and the beamer's sung fill grows up to it,
    /// so the fill edge always matches the score.
    /// </summary>
    public double SungBeatAt(double positionSec, int playerId)
        => BeatAt(positionSec) - BeatMath.MsToBeats(Song.Bpm, _players[playerId].Player.MicDelayMs * Speed);

    /// <summary>Final standings, highest first.</summary>
    public IReadOnlyList<(int PlayerId, int Score, int MaxScore)> Standings()
        => _players.Values.Select(p => (p.Scorer.PlayerId, p.Scorer.Score, p.Scorer.MaxScore)).OrderByDescending(x => x.Score).ToList();

    /// <summary>
    /// The most a player could have scored by <paramref name="positionSec"/> — up to the beat their mic had delivered
    /// (<see cref="SungBeatAt"/>), since later beats were never judged. The full maximum once the song is through.
    /// </summary>
    public int PossibleScoreAt(double positionSec, int playerId) => Scorer(playerId).MaxScoreUntil(SungBeatAt(positionSec, playerId));

    /// <summary>Last beat of the song across all tracks — playback may stop shortly after.</summary>
    public int LastBeat => Song.Notes!.Max(t => t.Lines.Count > 0 ? t.Lines[^1].EndBeat : 0);
}
