namespace UltrastarDJ.Core.Songs;

/// <summary>UltraStar note kinds. The character is the first token of a note line.</summary>
public enum NoteType
{
    /// <summary><c>:</c></summary>
    Normal,
    /// <summary><c>*</c> — double points.</summary>
    Golden,
    /// <summary><c>F</c> — no pitch check, no points.</summary>
    Freestyle,
    /// <summary><c>R</c> — any sound scores.</summary>
    Rap,
    /// <summary><c>G</c> — rap with double points.</summary>
    RapGolden,
}

/// <summary>One syllable. Beats may be negative (notes before <c>#GAP</c>).</summary>
public sealed record Note(NoteType Type, int StartBeat, int LengthBeats, int UsPitch, string Syllable)
{
    public int EndBeat => StartBeat + LengthBeats;
    public bool IsRap => Type is NoteType.Rap or NoteType.RapGolden;
    public bool IsGolden => Type is NoteType.Golden or NoteType.RapGolden;
    public bool IsScorable => Type != NoteType.Freestyle;
}

/// <summary>A phrase (between two <c>-</c> line breaks). Rendered as one lyrics line / one note-lane page.</summary>
public sealed record LyricLine(int StartBeat, IReadOnlyList<Note> Notes)
{
    /// <summary>Use this, not <see cref="StartBeat"/>, as the lower bound: the first line's StartBeat is 0 regardless of its notes.</summary>
    public int FirstNoteBeat => Notes.Count > 0 ? Notes[0].StartBeat : StartBeat;
    public int EndBeat => Notes.Count > 0 ? Notes[^1].EndBeat : StartBeat;
}

/// <summary>All phrases of one voice. <see cref="Player"/> is 0 for P1, 1 for P2 (duets).</summary>
public sealed record NoteTrack(int Player, IReadOnlyList<LyricLine> Lines)
{
    public IEnumerable<Note> AllNotes => Lines.SelectMany(l => l.Notes);
}

/// <summary>
/// A song from any source, normalised. Paths are absolute. <see cref="Notes"/> is loaded on demand
/// (library scans only parse the header).
/// </summary>
public sealed record Song
{
    /// <summary>Stable id: <c>{SourceId}::{TxtPath}</c> for local songs, <c>usdb::{id}</c> for USDB.</summary>
    public required string Id { get; init; }
    public required string SourceId { get; init; }

    public required string Title { get; init; }
    public required string Artist { get; init; }
    /// <summary>UltraStar BPM as written in the file (quarter-beats; real beats/min = 4×).</summary>
    public required double Bpm { get; init; }
    /// <summary><c>#GAP</c> — audio time of beat 0, in milliseconds.</summary>
    public double GapMs { get; init; }
    public int? Year { get; init; }
    public string? Language { get; init; }
    public string? Genre { get; init; }
    public string? Edition { get; init; }
    public string? Creator { get; init; }
    /// <summary>Duet singers named in the file (<see cref="SongHeader.Voice1"/>), for "Voice 1 — Bradley Cooper".</summary>
    public string? Voice1 { get; init; }
    public string? Voice2 { get; init; }
    public string? Comment { get; init; }
    /// <summary>
    /// <c>#TAGS</c>: the DJ's own keywords ("Christmas, Party"), split with <see cref="ValueList.TagSeparators"/>. The
    /// entry <see cref="DraftTag"/> is reserved: Ultrastar Creator Tool generated the chart and nobody checked it yet.
    /// </summary>
    public string? Tags { get; init; }

    /// <summary>The reserved <see cref="Tags"/> entry of an automatically generated chart (any case).</summary>
    public const string DraftTag = "Draft";

    /// <summary>A generated chart: singable, but notes and timing may be off.</summary>
    public bool IsDraft => ValueList.Contains(Tags, DraftTag, ValueList.TagSeparators);

    public string? TxtPath { get; init; }
    public string? AudioPath { get; init; }
    /// <summary><c>#VOCALS</c> — optional vocal stem, distinct from the full <c>#MP3</c> mix.</summary>
    public string? VocalsPath { get; init; }
    /// <summary><c>#INSTRUMENTAL</c> — optional backing track without vocals.</summary>
    public string? InstrumentalPath { get; init; }
    public string? VideoPath { get; init; }
    public string? CoverPath { get; init; }
    public string? BackgroundPath { get; init; }
    public string? YouTubeId { get; init; }

    /// <summary><c>#VIDEOGAP</c> in seconds (may be fractional).</summary>
    public double? VideoGapSec { get; init; }
    /// <summary><c>#START</c> in seconds.</summary>
    public double? StartSec { get; init; }
    /// <summary><c>#END</c> in milliseconds (as in the file).</summary>
    public double? EndMs { get; init; }

    public IReadOnlyList<NoteTrack>? Notes { get; init; }

    public int? UsdbId { get; init; }
    /// <summary>
    /// Two voices (UltraStar duet): a <c>P2</c> line in the notes of a local file, or "[DUET]" in a USDB title (USDB's
    /// convention — known before the txt is fetched).
    /// </summary>
    public bool IsDuet { get; init; }
    public int? UsdbViews { get; init; }
    /// <summary>When the song last changed on USDB (Unix seconds, from the catalog). Newer than a cached text → refetch.</summary>
    public long? UsdbMtime { get; init; }

    /// <summary>
    /// Popularity 0–4 from USDB views (100/500/1000/2000+), as in the prototype; <c>null</c> for local songs.
    /// USDB's own rating column is not used: the song list renders it as images, so the scraper only sees 0.
    /// </summary>
    public int? Stars => UsdbViews switch
    {
        null => null,
        >= 2000 => 4,
        >= 1000 => 3,
        >= 500 => 2,
        >= 100 => 1,
        _ => 0,
    };

    public bool HasLocalAudio => !string.IsNullOrEmpty(AudioPath) || !string.IsNullOrEmpty(VocalsPath);
    public bool HasVocalStem => !string.IsNullOrEmpty(VocalsPath);
    public bool HasInstrumental => !string.IsNullOrEmpty(InstrumentalPath);
    public bool HasLocalVideo => !string.IsNullOrEmpty(VideoPath);
    public bool HasYouTube => !string.IsNullOrEmpty(YouTubeId);
    /// <summary>YouTube is the only audio source → needs internet.</summary>
    public bool RequiresInternet => HasYouTube && !HasLocalAudio && !HasLocalVideo;
}
