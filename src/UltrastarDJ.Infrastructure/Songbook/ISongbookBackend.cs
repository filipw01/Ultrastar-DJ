using UltrastarDJ.Core.Songbook;

namespace UltrastarDJ.Infrastructure.Songbook;

/// <summary>What guests see of a song in "now playing" and the queue.</summary>
public sealed record SongbookSong(string Id, string Artist, string Title, int? Year, string? Language, string Source);

/// <summary>One of the guest's own requests, with its status in words ("Waiting", "In the queue #2", …).</summary>
public sealed record SongbookMine(string Id, string SongId, string Title, string Artist, string Status, bool CanCancel);

/// <summary>The outcome of a guest's request: refused with a reason, or accepted for the DJ to decide.</summary>
public sealed record SongbookRequestResult(bool Ok, bool UnknownSong, string? Message);

/// <summary>
/// Live state shown at the top of the guest page. <see cref="LibraryVersion"/> changes when the library does
/// (drive plugged in, source switched off); the phone then fetches the catalog again. <see cref="Mine"/> are this
/// phone's requests; <see cref="Taken"/> marks songs already requested or queued ("Requested", "In the queue #3").
/// <see cref="Session"/> is new on every app start: a phone that sees it change tells its guest that earlier
/// requests are still with the DJ but no longer shown.
/// </summary>
public sealed record SongbookState(SongbookSong? NowPlaying, IReadOnlyList<SongbookSong> Queue, int SongCount, int LibraryVersion,
    IReadOnlyList<SongbookMine> Mine, IReadOnlyDictionary<string, string> Taken, bool RequestsOpen, string Session, bool DjAvailable);

/// <summary>A song in the DJ phone's queue or request list.</summary>
public sealed record SongbookDjSong(string Id, string Title, string Artist, string? Guest, bool Available, bool Blacklisted, bool IsNext);

/// <summary>A singer available on a display and whether they are selected for the next song.</summary>
public sealed record SongbookDjPlayer(int Id, string Name, bool Selected, double MixGain, bool Muted, int? Voice);

/// <summary>Live state for the authenticated DJ phone page.</summary>
public sealed record SongbookDjState(string Playback, string? Title, string? Artist, bool IsDuet, string Mode,
    bool HasTrackMix, double VocalsGain, double InstrumentalGain,
    bool CanLoad, bool CanPlay,
    bool CanPause, bool CanResume, bool CanStop, bool CanHome, bool CanPreview, bool RequestsOpen,
    bool CanCancelLoad, bool CanManageSongSetup, double Speed, double GameGain, int LibraryVersion,
    IReadOnlyList<SongbookDjSong> Queue, IReadOnlyList<SongbookDjSong> Requests,
    IReadOnlyList<SongbookDjPlayer> Players);

/// <summary>A command from the DJ phone page. Only the fields for the named action are used.</summary>
public sealed record SongbookDjAction(string? Action, string? SongId, string? RequestId, int[]? PlayerIds,
    int? PlayerId, bool? Open, bool? Muted, bool? ConfirmBlacklisted, string? Mode, double? Value,
    int[]? Voice1PlayerIds, int[]? Voice2PlayerIds);

/// <summary>Whether a DJ phone command ran and an optional user-facing reason if it could not.</summary>
public sealed record SongbookDjResult(bool Ok, string? Message);

/// <summary>
/// What the guest server needs from the app. Implemented by the App layer; every member may be called from
/// Kestrel worker threads and must marshal itself where needed.
/// </summary>
public interface ISongbookBackend
{
    /// <summary>Bumped whenever <see cref="Catalog"/> would change.</summary>
    int LibraryVersion { get; }

    /// <summary>The playable library for phones to search and filter themselves.</summary>
    SongbookCatalog Catalog();

    /// <param name="clientId">The phone's random id (its own requests), or null.</param>
    Task<SongbookState> StateAsync(string? clientId);

    Task<SongbookRequestResult> RequestAsync(string songId, string guestName, string clientId);

    /// <summary>Withdraws the phone's own request while the DJ has not decided.</summary>
    Task<bool> CancelAsync(string requestId, string clientId);

    /// <summary>
    /// The phone pages' texts in the browser's preferred language (for example "de-CH,de,en"), else English.
    /// Returns that language's code and the relevant translations.
    /// </summary>
    (string Language, IReadOnlyDictionary<string, string> Texts) GuestTexts(string? acceptLanguages);

    /// <summary>The languages the guest page can switch to: code and name in itself ("de", "Deutsch").</summary>
    IReadOnlyList<(string Code, string Name)> GuestLanguages();

    /// <summary>YouTube id for a guest's preview; USDB songs fetch their text for it (cached). Null if there is none.</summary>
    Task<string?> YouTubeIdAsync(string songId, CancellationToken ct);

    /// <summary>Current state for the authenticated mobile DJ console.</summary>
    Task<SongbookDjState> DjStateAsync();

    /// <summary>Runs a validated mobile DJ command on the UI thread.</summary>
    Task<SongbookDjResult> DjActionAsync(SongbookDjAction action);
}
