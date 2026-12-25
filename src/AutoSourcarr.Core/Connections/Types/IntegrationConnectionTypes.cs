namespace AutoSourcarr.Core.Connections.Types;

/// <summary>
/// Phase 7 integration connection types (metadata providers, Komf, MalwareBazaar, Suwayomi) for registration in
/// ConnectionTypes next to the solver types. Order is the Connections menu order.
/// </summary>
public static class IntegrationConnectionTypes
{
    public static IReadOnlyList<IConnectionType> All { get; } =
    [
        new SuwayomiConnectionType(),
        new MangaDexConnectionType(),
        new AniListConnectionType(),
        new MangaUpdatesConnectionType(),
        new MyAnimeListConnectionType(),
        new KitsuConnectionType(),
        new MangaBakaConnectionType(),
        new BangumiConnectionType(),
        new KomfConnectionType(),
        new MalwareBazaarConnectionType(),
        TranslationConnectionType.LibreTranslate,
        // 0.6.1 (SET-11): the notification channels (Discord, webhook, email).
        .. NotificationConnectionTypes.All,
    ];
}
