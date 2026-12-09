using UltrastarDJ.Core.Songs;

namespace UltrastarDJ.Core.Game;

/// <summary>
/// The DJ's pick for a duet: one or more players may share either voice. One selected player sings both voices
/// merged (<see cref="Solo"/>).
/// </summary>
public sealed record DuetChoice(IReadOnlyList<int> Voice1PlayerIds, IReadOnlyList<int> Voice2PlayerIds)
{
    public DuetChoice(int voice1PlayerId, int? voice2PlayerId)
        : this([voice1PlayerId], voice2PlayerId is { } id ? [id] : []) { }

    public int Voice1PlayerId => Voice1PlayerIds.Count > 0 ? Voice1PlayerIds[0] : 0;
    public int? Voice2PlayerId => Voice2PlayerIds.Count > 0 ? Voice2PlayerIds[0] : null;

    /// <summary>One player sings both voices, merged.</summary>
    public static DuetChoice Solo(int playerId) => new(playerId, null);
}

/// <summary>
/// Who sings a song, and which voice (note track). Solo: everyone set up, voice 1. Duet: all players assigned by the DJ
/// to either voice; by default the first two set up take one voice each. A
/// single player sings both voices merged (<see cref="BothVoices"/>).
/// </summary>
public static class DuetVoices
{
    /// <summary>The singer sings both voices, merged into one track.</summary>
    public const int BothVoices = -1;

    /// <param name="available">Players set up to sing (mic, on an open display), in player order.</param>
    /// <param name="tracks">Voices in the song (2 = duet).</param>
    /// <param name="chosen">The DJ's pick; ignored when a selected player is no longer set up or appears on both voices.</param>
    public static IReadOnlyList<(int PlayerId, int Voice)> Singers(IReadOnlyList<int> available, int tracks, DuetChoice? chosen)
    {
        if (tracks < 2)
        {
            return [.. available.Select(id => (id, 0))];
        }

        if (available.Count == 1)
        {
            return [(available[0], BothVoices)];
        }

        if (chosen is { } c)
        {
            int[] voice1 = [.. c.Voice1PlayerIds.Distinct()];
            int[] voice2 = [.. c.Voice2PlayerIds.Distinct()];
            HashSet<int> selected = [.. voice1, .. voice2];
            if (selected.Count > 0 && selected.IsSubsetOf(available) && !voice1.Intersect(voice2).Any())
            {
                if (selected.Count == 1)
                {
                    return [(selected.First(), BothVoices)];
                }

                return [.. voice1.Select(id => (id, 0)), .. voice2.Select(id => (id, 1))];
            }
        }

        return [.. available.Take(2).Select((id, i) => (id, i))];
    }

    /// <summary>
    /// Both voices as one track for a single singer: every phrase in time order; where a phrase of voice 2 overlaps
    /// one of voice 1 (sung together), voice 1's is kept — one person cannot sing both lines.
    /// </summary>
    public static NoteTrack Merge(IReadOnlyList<NoteTrack> tracks)
    {
        List<LyricLine> first = [.. tracks[0].Lines];
        List<LyricLine> merged = [.. first];
        foreach (NoteTrack other in tracks.Skip(1))
        {
            merged.AddRange(other.Lines.Where(l => !first.Any(f => l.FirstNoteBeat < f.EndBeat && f.FirstNoteBeat < l.EndBeat)));
        }

        return new NoteTrack(0, [.. merged.OrderBy(l => l.FirstNoteBeat)]);
    }
}
