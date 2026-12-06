using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Network.Structures;
using EasyCaching.InMemory;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace PriceInsight;

/// <remarks>
/// One instance per login session. The per-world <see cref="WorldPriceStore"/> outlives it, so a relog
/// (AutoRetainer cycles characters several times an hour) keeps the prices already fetched.
/// </remarks>
public class ItemPriceLookup : IDisposable {
    /// <summary>Everything that is only valid for one world; kept by <see cref="PriceInsightPlugin"/> across logouts.</summary>
    internal sealed class WorldPriceStore(uint worldId) {
        public uint WorldId { get; } = worldId;
        public readonly InMemoryCaching Cache = new("prices", new InMemoryCachingOptions { EnableReadDeepClone = false });
        // Live data seen on the in-game market board for this world - fresher than anything Universalis has.
        public readonly ConcurrentDictionary<uint, LiveWorldData> LiveWorldData = new();
        // When each cached entry was last written (Universalis fetch, live board merge or synthesis).
        public readonly ConcurrentDictionary<uint, DateTime> LastUpdated = new();
        public readonly ItemFailureCooldown Failures = new();
    }

    private readonly ConcurrentQueue<uint> requestedItems = new();
    // Inventory/saddlebag/retainer prefetch; held back (not dropped) while TCToolbox reports Universalis unstable.
    private readonly ConcurrentQueue<uint> prefetchItems = new();
    private readonly PrefetchHealthGate prefetchGate = new();
    private volatile bool prefetchDeferred;
    // Keyed by world too: a lookup still running for the world just left must not mask the same item on the new one.
    private readonly InFlightLookups<(uint WorldId, uint ItemId)> activeTasks = new();
    // Items whose cached entry is still shown while a forced (alt) refresh is in flight.
    private readonly ConcurrentDictionary<uint, byte> refreshingItems = new();
    // An entry younger than this is not worth re-fetching on a forced refresh.
    private static readonly TimeSpan FreshnessWindow = TimeSpan.FromMinutes(10);
    // A resolved entry that actually carries prices is cached long; a resolved-but-empty one
    // (item is marketable but nobody has it listed - common for legacy TC dyes) expires sooner so
    // the fallback gets another chance without hammering Universalis on every hover.
    private static readonly TimeSpan SuccessfulCacheDuration = TimeSpan.FromMinutes(90);
    private static readonly TimeSpan EmptyCacheDuration = TimeSpan.FromMinutes(10);
    private readonly PriceInsightPlugin plugin;
    private readonly CancellationTokenSource cancellationTokenSource = new();
    // With UseCurrentWorld it follows the character's current world (swapped by CheckReady on the framework
    // thread); otherwise it is the home world picked once per session.
    private readonly WorldFollower<WorldPriceStore> world;
    private WorldPriceStore? store => world.Store;
    // Framework thread only; counts one cache hit / cooldown skip per hovered item, not per tooltip update.
    private ulong lastCountedHoverItem;

    internal sealed record LiveWorldData {
        public DateTime OfferingsSeen { get; init; }
        public Listing? MinNq { get; init; }
        public Listing? MinHq { get; init; }
        public DateTime HistorySeen { get; init; }
        public Listing? RecentNq { get; init; }
        public Listing? RecentHq { get; init; }
    }

    public ItemPriceLookup(PriceInsightPlugin plugin) {
        this.plugin = plugin;
        world = new WorldFollower<WorldPriceStore>(plugin.WorldStores);
        Task.Run(ProcessQueue, cancellationTokenSource.Token)
            // Silently ignore cancel
            .ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnCanceled);
    }

    /// <summary>Framework thread only (reads the local player and may swap the tracked world).</summary>
    public bool CheckReady() {
        var follow = plugin.Configuration.UseCurrentWorld;
        if (store != null && !follow)
            return true;
        var localPlayer = Service.ObjectTable.LocalPlayer;
        if (localPlayer == null) return store != null;
        if (world.Update(follow, localPlayer.CurrentWorld.RowId, localPlayer.HomeWorld.RowId) is { } change) {
            if (change.From is { } from) {
                // Refresh markers belong to lookups of the world just left; they would never be cleared.
                refreshingItems.Clear();
                Service.PluginLog.Information($"[PriceInsight] 目前世界由 {WorldName(from)} 換成 {WorldName(change.To)}，之後查 {WorldName(change.To)} 的價格；還在跑的舊世界查詢結果仍存回 {WorldName(from)} 的快取");
            }
            if (change.Evicted != null)
                Service.PluginLog.Debug($"Price cache: dropped world {change.Evicted}, keeping at most {PriceInsightPlugin.KeptWorlds} worlds");
        }
        return store != null;
    }

    private static string WorldName(uint worldId) =>
        UniversalisClientV2.WorldLookup.TryGetValue(worldId, out var w) ? $"{w.Name}({worldId})" : worldId.ToString();

    public (MarketBoardData? MarketBoardData, LookupState State) Get(ulong fullItemId, bool refresh) {
        if (!ToMarketableItemId(fullItemId, out var itemId))
            return (null, LookupState.NonMarketable);
        // A hover before anything else resolved the world (plugin loaded mid-session) used to send a
        // lookup without a world and fail; resolve it here instead.
        if (!CheckReady() || store is not { } s)
            return (null, LookupState.Faulted);

        var now = DateTime.Now;
        var suspended = plugin.UniversalisClientV2.IsSuspended(now);
        var cached = s.Cache.Get<MarketBoardData>(itemId.ToString()) is { IsNull: false, Value: var mbData } ? mbData : null;
        if (refresh && cached != null) {
            // Freshness guard: an entry fetched/merged moments ago has nothing to gain from a re-fetch.
            if (s.LastUpdated.TryGetValue(itemId, out var updated) && now - updated < FreshnessWindow)
                return (cached, LookupState.Marketable);
            if (suspended)
                return (cached, LookupState.Faulted);
            // Keep showing the old entry while the refresh lookup runs; it gets swapped out once
            // the fetch completes. Don't cancel an in-flight fetch - its result is fresh enough.
            refreshingItems[itemId] = 0;
            // Only the user queue counts: a prefetch entry for an already cached item is skipped
            // when taken, which would leave the refresh marker behind.
            if (!IsInFlight(s.WorldId, itemId) && !requestedItems.Contains(itemId))
                Enqueue(itemId, FetchSource.Alt);
            return (cached, LookupState.Refreshing);
        }

        var newHover = lastCountedHoverItem != fullItemId;
        lastCountedHoverItem = fullItemId;
        if (cached != null) {
            if (newHover)
                plugin.Stats.HoverCacheHit();
            return (cached, refreshingItems.ContainsKey(itemId) ? LookupState.Refreshing : LookupState.Marketable);
        }
        if (IsInFlight(s.WorldId, itemId))
            return (null, LookupState.Marketable);
        // Alt skips the per-item cooldown (the user asked explicitly) but not the circuit breaker.
        if (suspended)
            return (null, LookupState.Faulted);
        if (!refresh && s.Failures.IsCoolingDown(itemId, now)) {
            if (newHover)
                plugin.Stats.CooldownSkip();
            return (null, LookupState.Faulted);
        }

        if (!IsQueued(itemId))
            Enqueue(itemId, FetchSource.Hover);

        return (null, LookupState.Marketable);
    }

    private bool IsInFlight(uint worldId, uint itemId) => activeTasks.IsInFlight((worldId, itemId));

    // A held-back prefetch entry does not count: a hover must not wait for Universalis to recover.
    private bool IsQueued(uint itemId) =>
        requestedItems.Contains(itemId) || (!prefetchDeferred && prefetchItems.Contains(itemId));

    private void Enqueue(uint itemId, FetchSource source) {
        requestedItems.Enqueue(itemId);
        plugin.Stats.Queued(source, 1);
    }

    // Cache peek without lookup side effects (no enqueue, no state changes).
    public MarketBoardData? GetCached(ulong fullItemId) {
        if (!ToMarketableItemId(fullItemId, out var itemId) || store is not { } s)
            return null;
        return s.Cache.Get<MarketBoardData>(itemId.ToString()) is { IsNull: false, Value: var mbData } ? mbData : null;
    }

    /// <summary>Key items (2,000,000+) and collectables (500,000+) are never priced; HQ (1,000,000+) is.</summary>
    internal static bool IsPricedRange(ulong fullItemId) => fullItemId is not (>= 2000000 or >= 500000 and < 1000000);

    private static bool ToMarketableItemId(ulong fullItemId, out uint itemId, ExcelSheet<Item>? sheet = null) {
        itemId = (uint)(fullItemId % 500000);
        if (!IsPricedRange(fullItemId))
            return false;
        sheet ??= Service.DataManager.Excel.GetSheet<Item>();
        return sheet.GetRowOrDefault(itemId) is not null and not { ItemSearchCategory.RowId: 0 };
    }

    internal void Fetch(IEnumerable<uint> items, FetchSource source) {
        if (store is not { } s)
            return;
        var now = DateTime.Now;
        if (plugin.UniversalisClientV2.IsSuspended(now))
            return;
        var itemSheet = Service.DataManager.Excel.GetSheet<Item>();
        var queued = 0;
        foreach (var id in items) {
            if (!ToMarketableItemId(id, out var itemId, itemSheet))
                continue;
            if (s.Cache.Get(itemId.ToString()) != null) {
                plugin.Stats.PrefetchCacheHit();
                continue;
            }
            if (IsInFlight(s.WorldId, itemId))
                continue;
            if (s.Failures.IsCoolingDown(itemId, now)) {
                plugin.Stats.CooldownSkip();
                continue;
            }
            if (!requestedItems.Contains(itemId) && !prefetchItems.Contains(itemId)) {
                prefetchItems.Enqueue(itemId);
                queued++;
            }
        }

        if (queued > 0)
            plugin.Stats.Queued(source, queued);
    }

    private async Task ProcessQueue() {
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        while (await timer.WaitForNextTickAsync(cancellationTokenSource.Token)) {
            try {
                if (plugin.Stats.TryFlush(DateTime.Now) is { } summary)
                    Service.PluginLog.Information(summary);
                if (requestedItems.IsEmpty && prefetchItems.IsEmpty)
                    continue;
                var s = store;
                var items = LookupBatch.Take(requestedItems, prefetchItems, PrefetchAllowed,
                    id => s != null && (s.Cache.Get(id.ToString()) != null || IsInFlight(s.WorldId, id)));
                if (items.Count == 0)
                    continue;
                if (plugin.UniversalisClientV2.IsSuspended(DateTime.Now)) {
                    // Dropped, not marked as failed: nothing was asked, so the per-item cooldown must not start.
                    foreach (var id in items)
                        refreshingItems.TryRemove(id, out _);
                    plugin.ItemPriceTooltip.FetchFailed(items);
                    continue;
                }
                await FetchInternal(items);
            } catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested) {
                break;
            } catch (Exception e) {
                Service.PluginLog.Error(e, "Price lookup queue iteration failed");
            }
        }

        timer.Dispose();
    }

    // Queue loop only (thread pool), which is where the TCToolbox IPC may be called from.
    private bool PrefetchAllowed() {
        var deferred = prefetchGate.ShouldDefer(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), plugin.UniversalisHub.PausedUntilMs, out var started);
        prefetchDeferred = deferred;
        if (started) {
            plugin.Stats.PrefetchDeferred();
            Service.PluginLog.Information($"[PriceInsight] TCToolbox 回報 Universalis 不穩，預取先延後（{prefetchItems.Count} 件留在佇列）；滑鼠移到道具與 Alt 重整照常查。");
        }

        return !deferred;
    }

    // Market board packets arrive on the framework thread (hooked via InfoProxyItemSearch).
    // The board only ever shows listings of the world the player is on, so only accept them
    // when that world is the one this cache is tracking.
    private bool IsTrackedWorldCurrent() {
        return CheckReady() && Service.PlayerState.IsLoaded && Service.PlayerState.CurrentWorld.RowId == store?.WorldId;
    }

    public void ApplyMarketBoardOfferings(IMarketBoardCurrentOfferings currentOfferings) {
        if (!IsTrackedWorldCurrent() || store is not { } s)
            return;
        var now = DateTime.Now;
        foreach (var listings in currentOfferings.ItemListings.GroupBy(l => l.ItemId)) {
            Listing? minNq = null, minHq = null;
            foreach (var l in listings) {
                var listing = new Listing { Price = l.PricePerUnit, World = null, Datacenter = null, Time = now };
                if (l.IsHq)
                    minHq = Cheapest(minHq, listing);
                else
                    minNq = Cheapest(minNq, listing);
            }

            var itemId = listings.Key;
            s.LiveWorldData.AddOrUpdate(itemId,
                _ => new LiveWorldData { OfferingsSeen = now, MinNq = minNq, MinHq = minHq },
                (_, old) => {
                    // Pages of the same browse arrive within seconds - combine them; a later browse replaces.
                    if ((now - old.OfferingsSeen).TotalSeconds < 30) {
                        minNq = Cheapest(old.MinNq, minNq);
                        minHq = Cheapest(old.MinHq, minHq);
                    }

                    return old with { OfferingsSeen = now, MinNq = minNq, MinHq = minHq };
                });
            ApplyLiveDataToCachedEntry(s, itemId);
        }
    }

    public void ApplyMarketBoardHistory(IMarketBoardHistory history) {
        if (!IsTrackedWorldCurrent() || store is not { } s)
            return;
        Listing? recentNq = null, recentHq = null;
        foreach (var l in history.HistoryListings) {
            var listing = new Listing { Price = l.SalePrice, World = null, Datacenter = null, Time = l.PurchaseTime };
            if (l.IsHq)
                recentHq = MostRecent(recentHq, listing);
            else
                recentNq = MostRecent(recentNq, listing);
        }

        if (recentNq == null && recentHq == null)
            return;
        var now = DateTime.Now;
        s.LiveWorldData.AddOrUpdate(history.ItemId,
            _ => new LiveWorldData { HistorySeen = now, RecentNq = recentNq, RecentHq = recentHq },
            (_, old) => old with { HistorySeen = now, RecentNq = recentNq ?? old.RecentNq, RecentHq = recentHq ?? old.RecentHq });
        ApplyLiveDataToCachedEntry(s, history.ItemId);
    }

    private static Listing? Cheapest(Listing? a, Listing? b) => a == null ? b : b == null ? a : b.Price < a.Price ? b : a;

    private static Listing? MostRecent(Listing? a, Listing? b) => a == null ? b : b == null ? a : b.Time > a.Time ? b : a;

    private static void ApplyLiveDataToCachedEntry(WorldPriceStore s, uint itemId) {
        if (s.Cache.Get<MarketBoardData>(itemId.ToString()) is not { IsNull: false, Value: var mbData })
            return;
        var merged = MergeLiveWorldData(s, itemId, mbData);
        if (!ReferenceEquals(merged, mbData)) {
            // Keep the entry's own remaining lifetime: a short-lived (empty or synthesized) entry must still
            // expire on time so Universalis gets asked again for the scopes the board cannot see.
            var remaining = s.Cache.GetExpiration(itemId.ToString());
            if (remaining <= TimeSpan.Zero)
                return;
            s.Cache.Set(itemId.ToString(), merged, remaining < SuccessfulCacheDuration ? remaining : SuccessfulCacheDuration);
            s.LastUpdated[itemId] = DateTime.Now;
        }
    }

    // Overlay data the player just saw on the market board over the (often much older) Universalis
    // own-world data. Cross-world/datacenter scopes stay untouched - the board can't see those.
    private static MarketBoardData MergeLiveWorldData(WorldPriceStore s, uint itemId, MarketBoardData data) {
        if (!s.LiveWorldData.TryGetValue(itemId, out var live))
            return data;
        var result = data;
        var universalisMinTime = MostRecent(result.MinimumPrice.World.Nq, result.MinimumPrice.World.Hq)?.Time ?? DateTime.MinValue;
        if ((live.MinNq != null || live.MinHq != null) && live.OfferingsSeen > universalisMinTime) {
            result = result with {
                MinimumPrice = result.MinimumPrice with {
                    World = new() {
                        Nq = live.MinNq ?? result.MinimumPrice.World.Nq,
                        Hq = live.MinHq ?? result.MinimumPrice.World.Hq,
                    }
                }
            };
        }

        var universalisRecentTime = MostRecent(result.MostRecentPurchase.World.Nq, result.MostRecentPurchase.World.Hq)?.Time ?? DateTime.MinValue;
        if ((live.RecentNq != null || live.RecentHq != null) && live.HistorySeen > universalisRecentTime) {
            result = result with {
                MostRecentPurchase = result.MostRecentPurchase with {
                    World = new() {
                        Nq = MostRecent(live.RecentNq, result.MostRecentPurchase.World.Nq),
                        Hq = MostRecent(live.RecentHq, result.MostRecentPurchase.World.Hq),
                    }
                }
            };
        }

        return result;
    }

    // When Universalis has nothing for an item (failed lookup or no data uploaded - common on TC)
    // but the player has seen it on the market board, build an own-world-only entry from that.
    private static MarketBoardData? SynthesizeFromLiveData(WorldPriceStore s, uint itemId) {
        if (!s.LiveWorldData.TryGetValue(itemId, out var live))
            return null;
        if (live is { MinNq: null, MinHq: null, RecentNq: null, RecentHq: null })
            return null;
        if (!UniversalisClientV2.WorldLookup.TryGetValue(s.WorldId, out var world))
            return null;
        var (worldName, dcName, region) = world;
        var empty = new Quality<Listing> { Nq = null, Hq = null };
        var emptyValue = new Quality<double?> { Nq = null, Hq = null };
        return new MarketBoardData {
            HomeWorld = worldName,
            Datacenter = dcName,
            Region = region,
            MinimumPrice = new() { World = new() { Nq = live.MinNq, Hq = live.MinHq }, Datacenter = empty, Region = empty },
            MostRecentPurchase = new() { World = new() { Nq = live.RecentNq, Hq = live.RecentHq }, Datacenter = empty, Region = empty },
            AverageSalePrice = new() { World = emptyValue, Datacenter = emptyValue, Region = emptyValue },
            DailySaleVelocity = new() { World = emptyValue, Datacenter = emptyValue, Region = emptyValue },
        };
    }

    private Task<Dictionary<uint, MarketBoardData>?> FetchInternal(ICollection<uint> itemIds) {
        // The session token: it is only ever cancelled by Dispose (logout or unload).
        var token = cancellationTokenSource.Token;
        // Captured once so a batch can only ever write into the world it was asked for.
        var s = store;
        var worldId = s?.WorldId ?? 0;
        // Every item is registered before the request starts, so a lookup that finishes at once
        // (circuit breaker opened meanwhile) cannot remove its entry before it was added.
        return activeTasks.Run(itemIds.Select(id => (worldId, id)), FetchItemTask, (key, batch) => StoreItemResult(key.ItemId, batch));

        async Task StoreItemResult(uint id, Task<Dictionary<uint, MarketBoardData>?> batch) {
            try {
                var items = await batch;
                if (s == null)
                    return;
                if (items != null && items.TryGetValue(id, out var value)) {
                    var duration = value.HasAnyData() ? SuccessfulCacheDuration : EmptyCacheDuration;
                    s.Cache.Set(id.ToString(), value, duration);
                    s.LastUpdated[id] = DateTime.Now;
                    s.Failures.Clear(id);
                } else if (SynthesizeFromLiveData(s, id) is { } fromGameData) {
                    // Shorter lifetime so Universalis still gets retried for the cross-world scopes.
                    s.Cache.Set(id.ToString(), fromGameData, TimeSpan.FromMinutes(15));
                    s.LastUpdated[id] = DateTime.Now;
                } else if (!token.IsCancellationRequested) {
                    s.Failures.MarkFailed(id, DateTime.Now);
                }
            } catch (Exception) when (!token.IsCancellationRequested) {
                // The batch itself threw: start the cooldown so a hover shows the failure instead of
                // re-sending the same lookup at once; Alt still retries.
                s?.Failures.MarkFailed(id, DateTime.Now);
            } catch (Exception) {
                // Cancelled with the session: nothing to record.
            } finally {
                refreshingItems.TryRemove(id, out _);
            }
        }

        async Task<Dictionary<uint, MarketBoardData>?> FetchItemTask() {
            if (s == null)
                return null;
            var fetchStart = DateTime.Now;
            // 量測：這次載入內查過的件數（共用表裡多半是自己發布的，先問表也省不到別人的份）。
            var repeat = itemIds.Count(id => s.LastUpdated.ContainsKey(id));
            plugin.Stats.Sent(repeat, itemIds.Count - repeat);
            var result = await plugin.UniversalisClientV2.GetMarketBoardDataList(s.WorldId, itemIds, token);
            if (result != null) {
                // Overlay fresher own-world data seen on the in-game market board before it hits the tooltip/cache.
                foreach (var id in itemIds) {
                    if (result.TryGetValue(id, out var value))
                        result[id] = MergeLiveWorldData(s, id, value);
                }

                // A cancelled lookup belongs to a session or plugin that is going away: no tooltip writes.
                if (!token.IsCancellationRequested)
                    plugin.ItemPriceTooltip.Refresh(result);

                // Items the batch could not resolve (and that we cannot synthesize from live board
                // data) would otherwise leave the tooltip spinning on "being obtained.." forever.
                // Surface the failure hint so the user can alt-retry; items we do have live data for
                // are left to the synthesis path above and must not be reported as a failure.
                if (!token.IsCancellationRequested) {
                    var unresolvedItems = itemIds
                        .Where(id => !result.ContainsKey(id) && !s.LiveWorldData.ContainsKey(id))
                        .ToArray();
                    if (unresolvedItems.Length > 0)
                        plugin.ItemPriceTooltip.FetchFailed(unresolvedItems);
                }
            } else if (!token.IsCancellationRequested)
                // A cancelled lookup (alt-refresh requeues the item, logout/unload tears us down) is not a fetch failure.
                plugin.ItemPriceTooltip.FetchFailed(itemIds);
            Service.PluginLog.Debug($"Fetching {itemIds.Count} items took {(DateTime.Now - fetchStart).TotalMilliseconds:F0}ms");
            return result;
        }
    }

    public void Dispose() {
        cancellationTokenSource.Cancel();
    }
}
