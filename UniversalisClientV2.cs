using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Networking.Http;
using Dalamud.Utility;
using Lumina.Excel.Sheets;

namespace PriceInsight;

public class UniversalisClientV2 : IDisposable {
    private static readonly Dictionary<uint, string> Regions = new() { { 1, "Japan" }, { 2, "North-America" }, { 3, "Europe" }, { 4, "Oceania" } };
    // Built on first use, not in a static initializer: a row whose DataCenter does not resolve (World
    // layout shifted by a game update) must cost that one world, not fail the whole type and the plugin load.
    private static Dictionary<uint, (string Name, string DcName, string Region)>? worldLookup;

    internal static Dictionary<uint, (string Name, string DcName, string Region)> WorldLookup =>
        LazyInitializer.EnsureInitialized(ref worldLookup, BuildWorldLookup);

    private static Dictionary<uint, (string Name, string DcName, string Region)> BuildWorldLookup() {
        var lookup = new Dictionary<uint, (string Name, string DcName, string Region)>();
        var skipped = new List<uint>();
        foreach (var w in Service.DataManager.GetExcelSheet<World>()) {
            if (w.DataCenter.ValueNullable is not { } dc) {
                skipped.Add(w.RowId);
                continue;
            }
            lookup[w.RowId] = (w.Name.ExtractText(), dc.Name.ExtractText(), GetRegionName(dc));
        }

        if (skipped.Count > 0)
            Service.PluginLog.Warning($"[PriceInsight] 世界表有 {skipped.Count} 列的資料中心對不上（遊戲改版後欄位可能錯位），這些世界不查價：{string.Join(',', skipped.Take(20))}");
        return lookup;
    }

    // The World sheet still lists decommissioned and internal worlds, and Universalis answers for neither.
    // The sheet cannot tell them apart: on the Traditional Chinese service every world has IsPublic = false
    // (the eight live ones included) and UserType/DataCenter are identical across live and retired worlds.
    // So Universalis is the only authority: remember the world IDs it rejects and stop asking. Deliberately
    // session-scoped, not persisted: a reload re-probes, so a transient outage cannot write off a real world.
    private static readonly ConcurrentDictionary<uint, byte> UnrecognizedWorldIds = new();

    // World IDs in aggregated responses that are not in the World sheet; only throttles the log line.
    // Capped because a misbehaving response can carry a fresh garbage ID every time.
    private static readonly ConcurrentDictionary<uint, byte> UnknownResponseWorldIds = new();
    private const int UnknownResponseWorldIdLogCap = 20;

    // Universalis resets keep-alive connections that sat idle for well under .NET's 60 s default, and a
    // request sent on one fails at once. Retiring idle connections first costs one extra TLS handshake.
    private static readonly TimeSpan PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15);

    // A 50-item aggregated response is well under 1 MB; anything near this is not a price list.
    private const long MaxResponseBytes = 8 * 1024 * 1024;

    // At most this many v3 overview requests in flight (aggregated batches already go one at a time),
    // so all fleet plugins together stay under Universalis' 8 connections per IP.
    private const int OverviewConcurrency = 2;
    private readonly SemaphoreSlim overviewSlots = new(OverviewConcurrency, OverviewConcurrency);

    private readonly HappyEyeballsCallback happyEyeballsCallback;
    private readonly HttpClient httpClient;
    private readonly UniversalisStats stats;
    private readonly TcUniversalisHubClient hub;
    private readonly TcUniversalisHubPeek sharedTable;
    private readonly CircuitBreaker breaker = new();

    // Lookups that still failed after the retry because the connection dropped; reset by any lookup that completes.
    private int consecutiveDroppedConnections;

    // Worlds Universalis serves (/api/v2/worlds), asked once per load the first time a v3 fallback runs, so the
    // overview goes straight to the live worlds instead of first probing every world in the sheet. null result =
    // could not ask; then the per-world probing below still applies, and the list is asked again after a while.
    private readonly object knownWorldsGate = new();
    private Task<HashSet<uint>?>? knownWorlds;
    private DateTime knownWorldsRetryAt;
    private static readonly TimeSpan KnownWorldsRetryDelay = TimeSpan.FromMinutes(10);

    internal UniversalisClientV2(UniversalisStats stats, TcUniversalisHubClient hub, TcUniversalisHubPeek sharedTable) {
        this.stats = stats;
        this.hub = hub;
        this.sharedTable = sharedTable;
        happyEyeballsCallback = new HappyEyeballsCallback();
        httpClient = new HttpClient(new SocketsHttpHandler {
            AutomaticDecompression = DecompressionMethods.All, ConnectCallback = happyEyeballsCallback.ConnectCallback,
            PooledConnectionIdleTimeout = PooledConnectionIdleTimeout,
        }) { MaxResponseContentBufferSize = MaxResponseBytes };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"PriceInsight/{Assembly.GetExecutingAssembly().GetName().Version} ({Environment.OSVersion}) Dalamud/{Assembly.GetAssembly(typeof(Util))!.GetName().Version}");
    }

    /// <summary>True while the circuit breaker holds every request back after repeated failures.</summary>
    public bool IsSuspended(DateTime now) => breaker.IsOpen(now);

    private void RecordFailure() {
        stats.Failure();
        if (!breaker.RecordFailure(DateTime.Now))
            return;
        stats.BreakerOpened();
        Service.PluginLog.Warning($"[PriceInsight] Universalis 連續 {CircuitBreaker.Threshold} 次請求失敗，暫停查價 {CircuitBreaker.OpenDuration.TotalMinutes:F0} 分鐘；已快取的價格照常顯示。");
    }

    /// <summary>TCToolbox 共用表的命中：results 裡的件（已轉換，附取得時間 Unix 毫秒）與 aggregated 已知解不開的件。</summary>
    internal sealed record SharedTableHits(Dictionary<uint, (MarketBoardData Data, long FetchedAtMs)> Data, IReadOnlySet<uint> NotListed);

    /// <summary>
    /// 台服：先問 TCToolbox 共用表，只讀表、不連網、不擲例外。年齡 ≥ <paramref name="maxAge"/> 的不算命中。
    /// 回 null＝讀不到，呼叫端照舊全部自己查。
    /// </summary>
    internal SharedTableHits? PeekSharedTable(uint homeWorldId, IReadOnlyCollection<uint> itemIds, TimeSpan maxAge) {
        var hits = sharedTable.Peek(homeWorldId, itemIds, (long)maxAge.TotalMilliseconds, out var failed);
        if (failed)
            stats.PeekFailed();
        if (hits == null)
            return null;
        try {
            var data = new Dictionary<uint, (MarketBoardData Data, long FetchedAtMs)>();
            if (hits.FetchedAtMs.Count > 0) {
                if (!WorldLookup.TryGetValue(homeWorldId, out var homeWorld))
                    return null;
                var json = JsonSerializer.Deserialize<AggregatedMarketBoardData>(hits.Body);
                foreach (var item in json?.results ?? []) {
                    if (hits.FetchedAtMs.TryGetValue(item.itemId, out var at) && !data.ContainsKey(item.itemId))
                        data[item.itemId] = (item.ToMarketBoardData(homeWorldId, homeWorld, DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime), at);
                }
            }

            return new SharedTableHits(data, hits.NotListed);
        } catch (Exception) {
            // 表裡的元素轉不過來就整批照舊自己查；只計數，不逐次記錄。
            stats.PeekFailed();
            return null;
        }
    }

    /// <param name="notListed">台服：共用表說 aggregated 解不開的件，不送 aggregated、直接走 v3 備援。</param>
    public async Task<Dictionary<uint, MarketBoardData>?> GetMarketBoardDataList(
        uint homeWorldId, ICollection<uint> itemId, CancellationToken cancellationToken, IReadOnlySet<uint>? notListed = null) {
        if (IsSuspended(DateTime.Now))
            return null;
        try {
            // Universalis is a public service; intermittent 408/429/5xx (esp. 504, and 429 under
            // burst load) and reset keep-alive connections are routine. Retry once.
            var result = await UniversalisRetry.RunAsync(
                () => GetMarketBoardDataListOnce(homeWorldId, itemId, cancellationToken, notListed),
                ex => {
                    if (ex.StatusCode != null)
                        Service.PluginLog.Debug("Universalis returned {0} for itemIds {1}, retrying once.", ex.StatusCode, itemId);
                    else
                        Service.PluginLog.Information("Universalis connection dropped ({0}) for itemIds {1}, retrying once.",
                            DescribeDrop(ex), itemId);
                },
                cancellationToken);
            var previousDrops = Interlocked.Exchange(ref consecutiveDroppedConnections, 0);
            if (previousDrops > 0)
                Service.PluginLog.Information("Universalis lookups are working again after {0} consecutive dropped-connection failure(s).", previousDrops);
            breaker.RecordSuccess();
            return result;
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            // Expected cancellation (alt-refresh, logout cache clear, plugin unload) - not an error.
            Service.PluginLog.Verbose("Universalis lookup for itemIds {0} was cancelled.", itemId);
            return null;
        } catch (HttpRequestException ex) when (UniversalisRetry.IsResponseTooLarge(ex)) {
            // Not a connection or server-load problem, so the circuit breaker is left alone.
            ReportResponseTooLarge("itemIds", itemId);
            return null;
        } catch (HttpRequestException ex) when (UniversalisRetry.IsTransient(ex.StatusCode)) {
            // Still transient after the retry: server-side/rate-limit issue, not something the user can act on.
            Service.PluginLog.Warning("Universalis is having issues (HTTP {0}) while fetching itemIds {1}.", ex.StatusCode, itemId);
            RecordFailure();
            hub.Report(ex.StatusCode == HttpStatusCode.TooManyRequests ? TcUniversalisHubClient.OutcomeRateLimited : TcUniversalisHubClient.OutcomeTransient,
                UniversalisRetry.RetryAfterSeconds(ex));
            return null;
        } catch (HttpRequestException ex) when (UniversalisRetry.IsConnectionDropped(ex)) {
            // Network-level and outside the user's control; one line, the stack adds nothing.
            Service.PluginLog.Warning("Universalis connection dropped again after the retry ({0}) while fetching itemIds {1}; {2} in a row.",
                DescribeDrop(ex), itemId, Interlocked.Increment(ref consecutiveDroppedConnections));
            RecordFailure();
            hub.Report(TcUniversalisHubClient.OutcomeTransient, 0);
            return null;
        } catch (Exception ex) {
            Service.PluginLog.Error(ex, "Failed to retrieve data from Universalis for itemIds {0}.", itemId);
            RecordFailure();
            // HttpClient's own timeout surfaces as a cancellation the caller never asked for.
            if (ex is TaskCanceledException or TimeoutException)
                hub.Report(TcUniversalisHubClient.OutcomeTransient, 0);
            return null;
        }
    }

    private async Task<Dictionary<uint, MarketBoardData>?> GetMarketBoardDataListOnce(
        uint homeWorldId, ICollection<uint> requested, CancellationToken cancellationToken, IReadOnlySet<uint>? notListed) {
        // Checked once up front so no per-item conversion can throw on it and sink the batch.
        if (!WorldLookup.TryGetValue(homeWorldId, out var homeWorld)) {
            Service.PluginLog.Error("Home worldId {0} is not in the World sheet; skipping the Universalis lookup.", homeWorldId);
            return null;
        }

        var items = new Dictionary<uint, MarketBoardData>();
        var unresolvedItems = new HashSet<uint>();
        // 台服：共用表已知 aggregated 解不開的件直接進 v3 備援；其餘照舊送 aggregated，一件都不剩就不送。
        var itemId = notListed == null ? requested : requested.Where(id => !notListed.Contains(id)).ToList();
        if (notListed != null)
            unresolvedItems.UnionWith(requested.Where(notListed.Contains));
        if (itemId.Count > 0) {
            stats.AggregatedRequest(itemId.Count);
            var sentAt = Stopwatch.GetTimestamp();
            HttpResponseMessage response;
            try {
                response = await httpClient.GetAsync(
                    $"https://universalis.app/api/v2/aggregated/{homeWorldId}/{string.Join(',', itemId.Select(i => i.ToString()))}", cancellationToken);
            } finally {
                stats.RequestTook(Stopwatch.GetElapsedTime(sentAt), overview: false);
            }

            using var result = response;

            // 400 is not a failure here - see the else branch below. Every other non-OK status still
            // throws with its StatusCode attached so the caller's transient/permanent grading applies.
            if (result.StatusCode != HttpStatusCode.OK && result.StatusCode != HttpStatusCode.BadRequest) {
                throw new UniversalisStatusException("Invalid status code " + result.StatusCode, result.StatusCode,
                    UniversalisRetry.ReadRetryAfter(result, DateTimeOffset.UtcNow));
            }

            var fetchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (result.StatusCode == HttpStatusCode.OK) {
                // Read as text (not streamed) so the same body can be handed to TCToolbox's shared table.
                var body = await result.Content.ReadAsStringAsync(cancellationToken);
                var json = JsonSerializer.Deserialize<AggregatedMarketBoardData>(body);
                if (json == null) {
                    throw new HttpRequestException("Universalis returned null response");
                }

                if (hub.Publish(homeWorldId, itemId.ToArray(), 200, body, fetchedAtMs))
                    stats.HubPublished();

                if (json.results != null) {
                    foreach (var item in json.results) {
                        // Indexer rather than Add(): a duplicated itemId in the response would otherwise
                        // throw and lose the whole batch.
                        items[item.itemId] = item.ToMarketBoardData(homeWorldId, homeWorld);
                    }
                }

                unresolvedItems.UnionWith(json.failedItems ?? []);
            } else {
                // The aggregated endpoint returns 400 when every requested item is absent from
                // Universalis' current marketable-item list. This happens for dyes that remain
                // marketable on the Traditional Chinese client but were consolidated in global 7.5.
                unresolvedItems.UnionWith(itemId);
                // TCToolbox only trusts a 400 for a single item, so a multi-item 400 is not worth the call.
                if (itemId.Count == 1 && hub.Publish(homeWorldId, itemId.ToArray(), 400, null, fetchedAtMs))
                    stats.HubPublished();
            }
        }

        if (unresolvedItems.Count > 0) {
            Service.PluginLog.Debug(
                "Universalis aggregated data did not resolve itemIds {0}; trying the v3 overview endpoint.",
                unresolvedItems);
            // Keep fallback concurrency deliberately small. An inventory prefetch can contain dozens of
            // legacy dyes, and each overview request already fans out across every world in the DC, so
            // run a couple of items at a time rather than sequentially (slow) or all at once (rate-limited).
            foreach (var batch in unresolvedItems.Chunk(OverviewConcurrency)) {
                if (IsSuspended(DateTime.Now))
                    break;
                var fallbackResults = await Task.WhenAll(batch.Select(async unresolvedItem => {
                    try {
                        var data = await GetMarketBoardOverview(homeWorldId, unresolvedItem, cancellationToken);
                        breaker.RecordSuccess();
                        return (ItemId: unresolvedItem, Data: data, Error: (Exception?)null);
                    } catch (HttpRequestException ex) when (UniversalisRetry.IsResponseTooLarge(ex)) {
                        ReportResponseTooLarge("overview itemId", unresolvedItem);
                        return (ItemId: unresolvedItem, Data: (MarketBoardData?)null, Error: (Exception?)null);
                    } catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
                        // One item failing must not sink the rest of the batch; the user can re-hover to retry.
                        RecordFailure();
                        ReportOverviewFailure(ex);
                        return (ItemId: unresolvedItem, Data: (MarketBoardData?)null, Error: ex);
                    }
                }));

                foreach (var fallbackResult in fallbackResults) {
                    if (fallbackResult.Data != null)
                        items[fallbackResult.ItemId] = fallbackResult.Data;
                    else if (fallbackResult.Error != null)
                        Service.PluginLog.Warning(fallbackResult.Error,
                            "Universalis overview fallback failed for itemId {0}.", fallbackResult.ItemId);
                }
            }
        }

        // Returning an empty dictionary would make the caller call Refresh() with nothing in it,
        // which is a no-op that leaves the tooltip stuck on "loading" forever. null routes to
        // FetchFailed() instead, which shows the failure hint over any retained cache entry.
        return items.Count > 0 ? items : null;
    }

    /// <summary>
    /// Per-item fallback for items the aggregated endpoint refuses to resolve. The v3 endpoint takes
    /// explicit world IDs and does not filter against the global marketable-item list, so it still
    /// answers for items that are only marketable on the Traditional Chinese service.
    /// </summary>
    private async Task<MarketBoardData?> GetMarketBoardOverview(
        uint homeWorldId, uint itemId, CancellationToken cancellationToken) {
        if (!WorldLookup.TryGetValue(homeWorldId, out var homeWorld))
            return null;

        // A list that shares no world with this data center says nothing about it: ignore it.
        var served = await GetKnownWorldsAsync();
        if (served != null && !WorldLookup.Any(w => w.Value.DcName == homeWorld.DcName && served.Contains(w.Key)))
            served = null;
        bool Usable(uint worldId) => !UnrecognizedWorldIds.ContainsKey(worldId) && (served == null || served.Contains(worldId));

        // Keep the fallback bounded to the current data center; on the Traditional Chinese service
        // that data center is also the whole region, so nothing is lost by not widening it.
        var worldIds = WorldLookup
            .Where(w => w.Value.DcName == homeWorld.DcName && Usable(w.Key))
            .Select(w => w.Key)
            .OrderBy(w => w)
            .ToArray();
        if (worldIds.Length == 0)
            return null;

        // Does the queried data center cover the whole region? On the Traditional Chinese service it
        // does; elsewhere it does not, and the region scope must then be reported as "no data" rather
        // than silently equated to the single data center we asked about.
        var regionWorldIds = WorldLookup
            .Where(w => w.Value.Region == homeWorld.Region && Usable(w.Key))
            .Select(w => w.Key)
            .ToHashSet();
        var dcCoversRegion = regionWorldIds.SetEquals(worldIds);

        var (statusCode, overview, retryAfter) = await RequestMarketBoardOverview(worldIds, itemId, cancellationToken);
        if (statusCode == HttpStatusCode.NotFound) {
            // V3 normally returns 200 with empty arrays for an item nobody has listed. A 404 instead
            // means one of the supplied world IDs was not recognised. Retry each world on its own so a
            // single stale/invalid world cannot be mistaken for "this item has no market data at all".
            Service.PluginLog.Debug(
                "Universalis rejected the overview world list for itemId {0}; retrying individual worlds.",
                itemId);
            var successfulWorldIds = new List<uint>();
            var partialOverviews = new List<MarketOverview>();
            foreach (var batch in worldIds.Chunk(OverviewConcurrency)) {
                var worldResults = await Task.WhenAll(batch.Select(async worldId => {
                    var response = await RequestMarketBoardOverview([worldId], itemId, cancellationToken);
                    return (WorldId: worldId, response.StatusCode, response.Overview, response.RetryAfter);
                }));

                foreach (var worldResult in worldResults) {
                    if (worldResult.StatusCode == HttpStatusCode.OK && worldResult.Overview != null) {
                        successfulWorldIds.Add(worldResult.WorldId);
                        partialOverviews.Add(worldResult.Overview);
                    } else if (worldResult.StatusCode == HttpStatusCode.NotFound) {
                        // Write the world off so later lookups never ask again, and report it once
                        // per session instead of once per item. TryAdd is the throttle: it returns
                        // true only for a world we had not already recorded.
                        if (UnrecognizedWorldIds.TryAdd(worldResult.WorldId, 0))
                            Service.PluginLog.Information(
                                "Universalis does not recognize worldId {0} ({1}); excluding it from price lookups for the rest of this session.",
                                worldResult.WorldId,
                                WorldLookup.TryGetValue(worldResult.WorldId, out var unknownWorld) ? unknownWorld.Name : "?");
                    } else {
                        throw new UniversalisStatusException(
                            "Invalid fallback status code " + worldResult.StatusCode, worldResult.StatusCode, worldResult.RetryAfter);
                    }
                }
            }

            if (partialOverviews.Count == 0)
                throw new HttpRequestException("Universalis did not recognize any fallback worlds", null, statusCode);

            var dcComplete = successfulWorldIds.Count == worldIds.Length;
            return MarketOverview.Merge(itemId, partialOverviews)
                .ToMarketBoardData(homeWorldId, successfulWorldIds, dcComplete, dcComplete && dcCoversRegion);
        }

        if (statusCode != HttpStatusCode.OK)
            throw new UniversalisStatusException("Invalid fallback status code " + statusCode, statusCode, retryAfter);

        return overview?.ToMarketBoardData(homeWorldId, worldIds, true, dcCoversRegion);
    }

    private async Task<(HttpStatusCode StatusCode, MarketOverview? Overview, TimeSpan? RetryAfter)> RequestMarketBoardOverview(
        IReadOnlyCollection<uint> worldIds, uint itemId, CancellationToken cancellationToken) {
        var requestUri = $"https://universalis.app/api/v3/market/overview/{string.Join(',', worldIds)}/{itemId}";
        using var result = await GetOverviewWithRetry(requestUri, cancellationToken);
        // Unlike the aggregated path this deliberately does not throw on a non-OK status: the caller
        // grades 404 (unknown world) separately from other failures.
        if (result.StatusCode != HttpStatusCode.OK)
            return (result.StatusCode, null, UniversalisRetry.ReadRetryAfter(result, DateTimeOffset.UtcNow));

        await using var responseStream = await result.Content.ReadAsStreamAsync(cancellationToken);
        var overview = await JsonSerializer.DeserializeAsync<MarketOverview>(responseStream, cancellationToken: cancellationToken);
        return (result.StatusCode, overview, null);
    }

    /// <summary>
    /// v3 failures feed TCToolbox's shared health the same way aggregated ones do. A 404 (unknown world)
    /// is about the world list, not about Universalis being unwell, so it is not reported.
    /// </summary>
    private void ReportOverviewFailure(Exception ex) {
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } rateLimited)
            hub.Report(TcUniversalisHubClient.OutcomeRateLimited, UniversalisRetry.RetryAfterSeconds(rateLimited));
        else if (ex is HttpRequestException http && (UniversalisRetry.IsTransient(http.StatusCode) || UniversalisRetry.IsConnectionDropped(http)))
            hub.Report(TcUniversalisHubClient.OutcomeTransient, UniversalisRetry.RetryAfterSeconds(http));
        else if (ex is TaskCanceledException or TimeoutException)
            hub.Report(TcUniversalisHubClient.OutcomeTransient, 0);
    }

    private Task<HashSet<uint>?> GetKnownWorldsAsync() {
        lock (knownWorldsGate) {
            if (knownWorlds is { } asked && !(asked.IsCompleted && asked.Result == null && DateTime.Now >= knownWorldsRetryAt))
                return asked;
            return knownWorlds = AskKnownWorldsAsync();
        }
    }

    // Not tied to any one lookup's token: the answer is shared by every lookup of this load.
    private async Task<HashSet<uint>?> AskKnownWorldsAsync() {
        try {
            stats.OverviewRequest();
            using var result = await httpClient.GetAsync("https://universalis.app/api/v2/worlds", CancellationToken.None).ConfigureAwait(false);
            if (result.StatusCode == HttpStatusCode.OK) {
                await using var stream = await result.Content.ReadAsStreamAsync().ConfigureAwait(false);
                var worlds = await JsonSerializer.DeserializeAsync<List<UniversalisWorld>>(stream).ConfigureAwait(false);
                var ids = worlds?.Where(w => w.id != 0).Select(w => w.id).ToHashSet();
                if (ids is { Count: > 0 }) {
                    Service.PluginLog.Information($"[PriceInsight] Universalis 目前服務 {ids.Count} 個世界；v3 備援查價只問這些世界，不再逐一試資料中心裡的每個世界");
                    return ids;
                }
            }

            Service.PluginLog.Information($"[PriceInsight] 問不到 Universalis 的世界清單（HTTP {(int)result.StatusCode}），v3 備援照舊逐一試世界；{KnownWorldsRetryDelay.TotalMinutes:F0} 分鐘後再問");
        } catch (Exception e) {
            Service.PluginLog.Information($"[PriceInsight] 問不到 Universalis 的世界清單（{e.GetType().Name}），v3 備援照舊逐一試世界；{KnownWorldsRetryDelay.TotalMinutes:F0} 分鐘後再問");
        }

        knownWorldsRetryAt = DateTime.Now + KnownWorldsRetryDelay;
        return null;
    }

    /// <remarks>
    /// The fallback runs one request per unresolved item, so it is the path most likely to trip the
    /// rate limiter. It gets the same policy as the aggregated path (retry once) rather than its own,
    /// so there is a single definition of "transient" (<see cref="UniversalisRetry"/>).
    /// </remarks>
    private async Task<HttpResponseMessage> GetOverviewWithRetry(string requestUri, CancellationToken cancellationToken) {
        // The slot is held per request, never across a nested call, so the 404 per-world path cannot deadlock.
        await overviewSlots.WaitAsync(cancellationToken);
        var sentAt = Stopwatch.GetTimestamp();
        try {
            stats.OverviewRequest();
            return await UniversalisRetry.GetAsync(httpClient, requestUri, (statusCode, ex) => {
                stats.OverviewRequest();
                if (ex == null)
                    Service.PluginLog.Debug("Universalis overview returned {0} for {1}, retrying once.", statusCode, requestUri);
                else
                    Service.PluginLog.Information("Universalis connection dropped ({0}) for {1}, retrying once.", DescribeDrop(ex), requestUri);
            }, cancellationToken);
        } finally {
            stats.RequestTook(Stopwatch.GetElapsedTime(sentAt), overview: true);
            overviewSlots.Release();
        }
    }

    internal static void ReportUnknownResponseWorld(uint worldId, int price) {
        if (UnknownResponseWorldIds.Count >= UnknownResponseWorldIdLogCap || !UnknownResponseWorldIds.TryAdd(worldId, 0))
            return;
        var last = UnknownResponseWorldIds.Count >= UnknownResponseWorldIdLogCap;
        Service.PluginLog.Information(
            "Universalis returned unknown worldId {0} (price {1}) in aggregated data; ignoring that entry.{2}",
            worldId, price, last ? " Further unknown worldIds are not logged this session." : "");
    }

    /// <summary>Counts toward the hourly failure total but never toward the circuit breaker.</summary>
    private void ReportResponseTooLarge(string what, object ids) {
        stats.Failure();
        Service.PluginLog.Warning("Universalis response exceeded the {0} MB limit for {1} {2}; discarded, not retried.",
            MaxResponseBytes / (1024 * 1024), what, ids);
    }

    private static string DescribeDrop(Exception ex) {
        var root = ex.GetBaseException();
        return $"{root.GetType().Name}: {root.Message}";
    }

    /// <remarks>
    /// The Region column only enumerates the four global regions, so the Traditional Chinese,
    /// Chinese and Korean data centers all fall through to "unknown" and show up as such in the
    /// tooltip's region row. Map them by data center name instead.
    /// </remarks>
    private static string GetRegionName(WorldDCGroupType dc) {
        var dcName = dc.Name.ExtractText();
        return dcName switch {
            "陸行鳥" => "繁中服",
            "陆行鸟" or "莫古力" or "猫小胖" or "豆豆柴" => "中国",
            "한국" => "한국",
            _ => Regions.GetValueOrDefault(dc.Region) ?? "unknown",
        };
    }

    public void Dispose() {
        httpClient.Dispose();
        happyEyeballsCallback.Dispose();
    }
}

// ReSharper disable all
file class AggregatedMarketBoardData {
    public List<Result>? results { get; set; }
    public List<uint>? failedItems { get; set; }
}

internal class MarketOverview {
    public uint item { get; set; }
    public Dictionary<uint, long?>? updatedAt { get; set; }
    public List<OverviewListing>? listings { get; set; }
    public List<OverviewSale>? sales { get; set; }

    /// <summary>
    /// Combines the per-world overviews collected during the 404 fallback into one so the aggregate
    /// (min price, recent sale, average, velocity) is computed over every world that answered.
    /// </summary>
    public static MarketOverview Merge(uint itemId, IEnumerable<MarketOverview> overviews) {
        var overviewList = overviews.ToList();
        return new MarketOverview {
            item = itemId,
            updatedAt = overviewList
                .SelectMany(o => o.updatedAt ?? [])
                .GroupBy(entry => entry.Key)
                .ToDictionary(group => group.Key, group => group.Last().Value),
            listings = overviewList.SelectMany(o => o.listings ?? []).ToList(),
            sales = overviewList.SelectMany(o => o.sales ?? []).ToList(),
        };
    }

    public MarketBoardData ToMarketBoardData(
        uint homeWorldId, IReadOnlyCollection<uint> dcWorldIds, bool dcComplete, bool regionComplete) {
        var (homeWorld, dcName, region) = UniversalisClientV2.WorldLookup[homeWorldId];
        var homeWorldIds = new HashSet<uint> { homeWorldId };
        var dcWorldIdSet = dcWorldIds.ToHashSet();

        // When the DC (or region) query only partially resolved, report that scope as "no data"
        // rather than a minimum drawn from an incomplete world set that would mislead the user.
        return new MarketBoardData {
            HomeWorld = homeWorld,
            Datacenter = dcName,
            Region = region,
            MinimumPrice = new() {
                World = GetMinimumPrice(homeWorldIds),
                Datacenter = dcComplete ? GetMinimumPrice(dcWorldIdSet) : NoData<PriceInsight.Listing>(),
                Region = regionComplete ? GetMinimumPrice(dcWorldIdSet) : NoData<PriceInsight.Listing>(),
            },
            MostRecentPurchase = new() {
                World = GetMostRecentPurchase(homeWorldIds),
                Datacenter = dcComplete ? GetMostRecentPurchase(dcWorldIdSet) : NoData<PriceInsight.Listing>(),
                Region = regionComplete ? GetMostRecentPurchase(dcWorldIdSet) : NoData<PriceInsight.Listing>(),
            },
            AverageSalePrice = new() {
                World = GetAverageSalePrice(homeWorldIds),
                Datacenter = dcComplete ? GetAverageSalePrice(dcWorldIdSet) : NoData<double?>(),
                Region = regionComplete ? GetAverageSalePrice(dcWorldIdSet) : NoData<double?>(),
            },
            DailySaleVelocity = new() {
                World = GetDailySaleVelocity(homeWorldIds),
                Datacenter = dcComplete ? GetDailySaleVelocity(dcWorldIdSet) : NoData<double?>(),
                Region = regionComplete ? GetDailySaleVelocity(dcWorldIdSet) : NoData<double?>(),
            },
        };
    }

    private static Quality<T> NoData<T>() => new() { Nq = default, Hq = default };

    private Quality<PriceInsight.Listing> GetMinimumPrice(IReadOnlySet<uint> worldIds) => new() {
        Nq = GetMinimumPrice(worldIds, false),
        Hq = GetMinimumPrice(worldIds, true),
    };

    private PriceInsight.Listing? GetMinimumPrice(IReadOnlySet<uint> worldIds, bool hq) {
        var listing = listings?
            .Where(l => worldIds.Contains(l.world) && l.hq == hq && l.quantity > 0)
            .MinBy(l => l.UntaxedPrice);
        return listing == null ? null : ToListing(listing.UntaxedPrice, listing.world, listing.reviewedAt);
    }

    private Quality<PriceInsight.Listing> GetMostRecentPurchase(IReadOnlySet<uint> worldIds) => new() {
        Nq = GetMostRecentPurchase(worldIds, false),
        Hq = GetMostRecentPurchase(worldIds, true),
    };

    private PriceInsight.Listing? GetMostRecentPurchase(IReadOnlySet<uint> worldIds, bool hq) {
        var sale = sales?
            .Where(s => worldIds.Contains(s.world) && s.hq == hq)
            .MaxBy(s => s.saleTime);
        return sale == null ? null : ToListing(sale.price, sale.world, sale.saleTime);
    }

    private Quality<double?> GetAverageSalePrice(IReadOnlySet<uint> worldIds) => new() {
        Nq = GetAverageSalePrice(worldIds, false),
        Hq = GetAverageSalePrice(worldIds, true),
    };

    private double? GetAverageSalePrice(IReadOnlySet<uint> worldIds, bool hq) {
        if (IsRecentSalesTruncated(worldIds))
            return null;

        var recentSales = GetRecentSales(worldIds, hq).Where(s => s.quantity is > 0).ToList();
        var quantity = recentSales.Sum(s => (long)s.quantity!.Value);
        return quantity > 0 ? recentSales.Sum(s => (double)s.price * s.quantity!.Value) / quantity : null;
    }

    private Quality<double?> GetDailySaleVelocity(IReadOnlySet<uint> worldIds) => new() {
        Nq = GetDailySaleVelocity(worldIds, false),
        Hq = GetDailySaleVelocity(worldIds, true),
    };

    private double? GetDailySaleVelocity(IReadOnlySet<uint> worldIds, bool hq) {
        if (IsRecentSalesTruncated(worldIds))
            return null;

        var quantity = GetRecentSales(worldIds, hq)
            .Where(s => s.quantity is > 0)
            .Sum(s => (long)s.quantity!.Value);
        return quantity > 0 ? quantity / 4d : null;
    }

    private IEnumerable<OverviewSale> GetRecentSales(IReadOnlySet<uint> worldIds, bool hq) {
        var startOfWindow = GetSaleWindowStart();
        return sales?.Where(s => worldIds.Contains(s.world) && s.hq == hq && s.saleTime >= startOfWindow)
               ?? Enumerable.Empty<OverviewSale>();
    }

    // V3 overview caps the sales list at 20 entries per world. If a world already fills that cap
    // entirely from within the 3-day averaging window, older sales in the window were dropped and any
    // average/velocity computed from it would be understated - report nothing rather than a wrong number.
    private bool IsRecentSalesTruncated(IReadOnlySet<uint> worldIds) {
        var startOfWindow = GetSaleWindowStart();
        return worldIds.Any(worldId => {
            var worldSales = sales?.Where(s => s.world == worldId).ToList() ?? [];
            return worldSales.Count >= 20 && worldSales.Min(s => s.saleTime) >= startOfWindow;
        });
    }

    private static long GetSaleWindowStart() =>
        new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-3), TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static PriceInsight.Listing ToListing(long price, uint worldId, long timestamp) {
        UniversalisClientV2.WorldLookup.TryGetValue(worldId, out var world);
        return new PriceInsight.Listing {
            Price = price,
            World = world.Name,
            Datacenter = world.DcName,
            Time = timestamp > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp).LocalDateTime : null,
        };
    }
}

internal class UniversalisWorld {
    public uint id { get; set; }
    public string? name { get; set; }
}

internal class OverviewListing {
    public uint world { get; set; }
    public long reviewedAt { get; set; }
    public decimal price { get; set; }
    public int quantity { get; set; }
    public long total { get; set; }
    public bool hq { get; set; }

    // V3 overview returns a tax-inclusive total. Recover the original integer
    // per-unit listing price used by the aggregated endpoint and the game UI.
    public long UntaxedPrice => quantity > 0 && total > 0
        ? total * 20 / (21L * quantity)
        : (long)Math.Floor(price / 1.05m);
}

internal class OverviewSale {
    public uint world { get; set; }
    public bool hq { get; set; }
    public long price { get; set; }
    // Nullable: a malformed/absent quantity must not be silently read as 0 and skew the average.
    public int? quantity { get; set; }
    public long saleTime { get; set; }
}

file class Result {
    public uint itemId { get; set; }
    public Aggregate? nq { get; set; }
    public Aggregate? hq { get; set; }
    public List<WorldUploadTime>? worldUploadTimes { get; set; }

    // fallbackTime：台服共用表命中件傳它的取得時間，沒有上傳時間的列才不會顯示成「剛剛」。
    public MarketBoardData ToMarketBoardData(uint worldId, (string Name, string DcName, string Region) homeWorld, DateTime? fallbackTime = null) {
        var (worldName, dcName, region) = homeWorld;
        var worldUploadTimes = this.worldUploadTimes != null
            ? this.worldUploadTimes.ToDictionary(w => w.worldId, w => (DateTime)w.timestamp)
            : new Dictionary<uint, DateTime>();
        var worldUploadTime = worldUploadTimes.GetValueOrDefault(worldId, fallbackTime ?? DateTime.Now);
        var marketBoardData = new MarketBoardData {
            HomeWorld = worldName,
            Datacenter = dcName,
            Region = region,
            MinimumPrice = new() {
                World = new() {
                    Nq = this.nq?.minListing?.world?.ToListing(worldUploadTime, worldUploadTimes),
                    Hq = this.hq?.minListing?.world?.ToListing(worldUploadTime, worldUploadTimes),
                },
                Datacenter = new() {
                    Nq = this.nq?.minListing?.dc?.ToListing(worldUploadTime, worldUploadTimes),
                    Hq = this.hq?.minListing?.dc?.ToListing(worldUploadTime, worldUploadTimes),
                },
                Region = new() {
                    Nq = this.nq?.minListing?.region?.ToListing(worldUploadTime, worldUploadTimes),
                    Hq = this.hq?.minListing?.region?.ToListing(worldUploadTime, worldUploadTimes),
                }
            },
            MostRecentPurchase = new() {
                World = new() {
                    Nq = this.nq?.recentPurchase?.world,
                    Hq = this.hq?.recentPurchase?.world,
                },
                Datacenter = new() {
                    Nq = this.nq?.recentPurchase?.dc,
                    Hq = this.hq?.recentPurchase?.dc,
                },
                Region = new() {
                    Nq = this.nq?.recentPurchase?.region,
                    Hq = this.hq?.recentPurchase?.region,
                }
            },
            AverageSalePrice = new() {
                World = new() {
                    Nq = this.nq?.averageSalePrice?.world?.price > 0 ? this.nq?.averageSalePrice?.world?.price : null,
                    Hq = this.hq?.averageSalePrice?.world?.price > 0 ? this.hq?.averageSalePrice?.world?.price : null,
                },
                Datacenter = new() {
                    Nq = this.nq?.averageSalePrice?.dc?.price > 0 ? this.nq?.averageSalePrice?.dc?.price : null,
                    Hq = this.hq?.averageSalePrice?.dc?.price > 0 ? this.hq?.averageSalePrice?.dc?.price : null,
                },
                Region = new() {
                    Nq = this.nq?.averageSalePrice?.region?.price > 0 ? this.nq?.averageSalePrice?.region?.price : null,
                    Hq = this.hq?.averageSalePrice?.region?.price > 0 ? this.hq?.averageSalePrice?.region?.price : null,
                }
            },
            DailySaleVelocity = new() {
                World = new() {
                    Nq = this.nq?.dailySaleVelocity?.world?.quantity > 0 ? this.nq?.dailySaleVelocity?.world?.quantity : null,
                    Hq = this.hq?.dailySaleVelocity?.world?.quantity > 0 ? this.hq?.dailySaleVelocity?.world?.quantity : null,
                },
                Datacenter = new() {
                    Nq = this.nq?.dailySaleVelocity?.dc?.quantity > 0 ? this.nq?.dailySaleVelocity?.dc?.quantity : null,
                    Hq = this.hq?.dailySaleVelocity?.dc?.quantity > 0 ? this.hq?.dailySaleVelocity?.dc?.quantity : null,
                },
                Region = new() {
                    Nq = this.nq?.dailySaleVelocity?.region?.quantity > 0 ? this.nq?.dailySaleVelocity?.region?.quantity : null,
                    Hq = this.hq?.dailySaleVelocity?.region?.quantity > 0 ? this.hq?.dailySaleVelocity?.region?.quantity : null,
                },
            }
        };
        return marketBoardData;
    }
}

file class Aggregate {
    public Value? minListing { get; set; }
    public Value? recentPurchase { get; set; }
    public SaleValue? averageSalePrice { get; set; }
    public Value? dailySaleVelocity { get; set; }
}

file class Value {
    public Entry? world { get; set; }
    public Entry? dc { get; set; }
    public Entry? region { get; set; }
}

file class Entry {
    public int? price { get; set; }
    public uint? worldId { get; set; }
    public UnixMilliDateTime? timestamp { get; set; }
    public double? quantity { get; set; }

    public static implicit operator Listing?(Entry? e) {
        if (e == null || e.price == null)
            return null;
        string? world = null, datacenter = null;
        if (e.worldId != null) {
            // An unknown world drops the whole entry, price included: if the fields are shifted the
            // price is suspect too. Other entries and items in the batch are unaffected.
            if (!UniversalisClientV2.WorldLookup.TryGetValue(e.worldId.Value, out var known)) {
                UniversalisClientV2.ReportUnknownResponseWorld(e.worldId.Value, e.price.Value);
                return null;
            }
            (world, datacenter, _) = known;
        }

        return new Listing { Price = e.price.Value, Time = e.timestamp, World = world, Datacenter = datacenter };
    }

    public Listing? ToListing(DateTime defaultTime, Dictionary<uint, DateTime> worldUploadTimes) {
        var listing = (Listing?)this;
        if (listing == null)
            return null;
        var time = worldId != null ? worldUploadTimes.GetValueOrDefault(worldId.Value, defaultTime) : defaultTime;
        return listing with { Time = time };
    }
}

file class SaleValue {
    public SaleEntry? world { get; set; }
    public SaleEntry? dc { get; set; }
    public SaleEntry? region { get; set; }
}

file class SaleEntry {
    public double? price { get; set; }
}

file class WorldUploadTime {
    public required uint worldId { get; set; }
    public required UnixMilliDateTime timestamp { get; set; }
}
// ReSharper restore all
