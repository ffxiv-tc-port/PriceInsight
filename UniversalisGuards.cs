using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PriceInsight;

// 本檔假設與契約：不引用任何 Dalamud 型別（離線探針直接編這個檔）；時間一律由呼叫端傳入；
// 每個類別都可從任意執行緒呼叫。

/// <summary>哪些情況觸發了查價；只用於每小時彙總。</summary>
internal enum FetchSource { Login, Inventory, Saddlebag, Retainer, Hover, Alt }

internal static class PrefetchPolicy {
    /// <summary>
    /// 預取要不要做。<paramref name="multiModeEnabled"/> 為 null＝問不到 AutoRetainer（沒載入、端點或型別不符），
    /// 當成「沒開」照舊預取：問不到時寧可多查，也不要讓手動登入的使用者少了預取。
    /// </summary>
    public static bool ShouldPrefetch(bool prefetchEnabled, bool skipDuringMultiMode, bool? multiModeEnabled) =>
        prefetchEnabled && !(skipDuringMultiMode && multiModeEnabled == true);
}

/// <summary>
/// 預取（登入／背包／鞍囊／僱員）要不要因為 TCToolbox 共用的「Universalis 不穩」狀態延後。只延後、不丟；
/// 使用者觸發的查詢（滑鼠移上、Alt）不經過這裡。只由查價佇列那一條迴圈呼叫。
/// </summary>
internal sealed class PrefetchHealthGate {
    private long pausedUntilMs;

    public bool Deferred { get; private set; }

    /// <param name="readPausedUntil">讀暫停到期的 Unix 毫秒（0＝不暫停）；暫停期間不重讀。</param>
    /// <param name="started">這次讀到新的一段暫停（統計「延後幾次」用）。</param>
    public bool ShouldDefer(long nowMs, Func<long> readPausedUntil, out bool started) {
        started = false;
        if (nowMs < pausedUntilMs)
            return Deferred = true;
        var until = readPausedUntil();
        if (until <= nowMs)
            return Deferred = false;
        pausedUntilMs = until;
        started = true;
        return Deferred = true;
    }
}

/// <summary>
/// 送 aggregated 前先問 TCToolbox 共用表（<c>TcUniversalisHubPeek</c>）的取捨。只換資料來源、不改新鮮度：
/// 命中件的快取期限＝自己的期限減資料年齡（年齡由共用表的取得時間算）。
/// </summary>
internal static class SharedTablePolicy {
    /// <summary>哪些件可以先問共用表：開關開著，而且不是使用者按 Alt 強制重查的件（那些一律照舊問 Universalis）。</summary>
    public static List<uint> Peekable(IEnumerable<uint> batch, bool enabled, Func<uint, bool> forced) {
        var ids = new List<uint>();
        if (!enabled)
            return ids;
        foreach (var id in batch) {
            if (!forced(id))
                ids.Add(id);
        }

        return ids;
    }

    /// <summary>命中件還能放多久；≤0＝已經不夠新，當沒命中照舊送。</summary>
    public static TimeSpan Remaining(TimeSpan ttl, long fetchedAtMs, long nowMs) =>
        ttl - TimeSpan.FromMilliseconds(Math.Max(0, nowMs - fetchedAtMs));
}

internal static class LookupBatch {
    public const int MaxItems = 50;

    /// <summary>
    /// 先取使用者觸發的，再用預取補滿到 <see cref="MaxItems"/>；<paramref name="includePrefetch"/> 為 false 時預取原地留著。
    /// <paramref name="alreadyHandled"/>：取出時已有快取或正在查的預取件直接略過，延後期間被滑鼠查過的不會再送一次。
    /// </summary>
    public static HashSet<uint> Take(ConcurrentQueue<uint> requested, ConcurrentQueue<uint> prefetch, Func<bool> includePrefetch,
        Func<uint, bool> alreadyHandled) {
        var items = new HashSet<uint>();
        while (items.Count < MaxItems && requested.TryDequeue(out var item))
            items.Add(item);
        if (items.Count >= MaxItems || prefetch.IsEmpty || !includePrefetch())
            return items;
        while (items.Count < MaxItems && prefetch.TryDequeue(out var item)) {
            if (!items.Contains(item) && !alreadyHandled(item))
                items.Add(item);
        }

        return items;
    }
}

/// <summary>
/// 進行中的查詢（每件一筆）。契約：一批的每件都先登記、才開始送；每件在那批結束後一定自己移除，
/// 而且只移除自己這批登記的那筆（同一件被較新的一批重登記時不會被舊的一批清掉）。
/// </summary>
internal sealed class InFlightLookups<TKey> where TKey : notnull {
    private readonly ConcurrentDictionary<TKey, (Task Task, object Batch)> entries = new();

    public int Count => entries.Count;

    /// <summary>還沒結束的才算在途；已結束卻還留著的順手移除。</summary>
    public bool IsInFlight(TKey key) {
        if (!entries.TryGetValue(key, out var entry))
            return false;
        if (!entry.Task.IsCompleted)
            return true;
        entries.TryRemove(new KeyValuePair<TKey, (Task, object)>(key, entry));
        return false;
    }

    /// <param name="start">送出這一批；可以同步完成或擲例外。</param>
    /// <param name="onItem">每件的收尾，拿到的是這一批的結果（可能故障或取消）；它擲的例外只會被吞掉。</param>
    /// <returns><paramref name="start"/> 的結果。</returns>
    public Task<T> Run<T>(IEnumerable<TKey> keys, Func<Task<T>> start, Func<TKey, Task<T>, Task> onItem) {
        var batch = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var key in keys)
            entries[key] = (Item(key), batch);

        Task<T> started;
        try {
            started = start();
        } catch (Exception e) {
            started = Task.FromException<T>(e);
        }

        started.ContinueWith(t => {
            if (t.IsFaulted)
                batch.TrySetException(t.Exception!.InnerExceptions);
            else if (t.IsCanceled)
                batch.TrySetCanceled();
            else
                batch.TrySetResult(t.Result);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return started;

        async Task Item(TKey key) {
            try {
                await batch.Task.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                await onItem(key, batch.Task);
            } catch (Exception) {
                // onItem 自己負責記錄；這裡只保證一定走到 finally。
            } finally {
                if (entries.TryGetValue(key, out var entry) && ReferenceEquals(entry.Batch, batch))
                    entries.TryRemove(new KeyValuePair<TKey, (Task, object)>(key, entry));
            }
        }
    }
}

/// <summary>單一道具查詢失敗後的冷卻：冷卻期內不再自動重查（滑鼠移上與預取都不送），使用者按 Alt 不受限。</summary>
internal sealed class ItemFailureCooldown {
    public static readonly TimeSpan Duration = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<uint, DateTime> failedAt = new();

    public void MarkFailed(uint itemId, DateTime now) => failedAt[itemId] = now;

    public void Clear(uint itemId) => failedAt.TryRemove(itemId, out _);

    public bool IsCoolingDown(uint itemId, DateTime now) {
        if (!failedAt.TryGetValue(itemId, out var at))
            return false;
        if (now - at < Duration)
            return true;
        failedAt.TryRemove(new KeyValuePair<uint, DateTime>(itemId, at));
        return false;
    }
}

/// <summary>
/// 連續 <see cref="Threshold"/> 次請求失敗就停 <see cref="OpenDuration"/>。停完放行；
/// 只有成功才把計數歸零，所以停完後第一個請求又失敗會立刻再停。
/// </summary>
internal sealed class CircuitBreaker {
    public const int Threshold = 5;
    public static readonly TimeSpan OpenDuration = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private int consecutiveFailures;
    private DateTime openUntil = DateTime.MinValue;

    public bool IsOpen(DateTime now) {
        lock (gate)
            return now < openUntil;
    }

    /// <returns>這次失敗讓斷路器打開時為 true（呼叫端據此只記一行）。</returns>
    public bool RecordFailure(DateTime now) {
        lock (gate) {
            consecutiveFailures++;
            if (consecutiveFailures < Threshold || now < openUntil)
                return false;
            openUntil = now + OpenDuration;
            return true;
        }
    }

    /// <returns>成功前累積的連續失敗數。</returns>
    public int RecordSuccess() {
        lock (gate) {
            var previous = consecutiveFailures;
            consecutiveFailures = 0;
            return previous;
        }
    }
}

/// <summary>按世界分開保留的狀態，最多 <c>capacity</c> 個世界，超過就丟最久沒用到的那個。</summary>
internal sealed class WorldStoreSet<T> where T : class {
    private readonly object gate = new();
    private readonly int capacity;
    private readonly Func<uint, T> factory;
    private readonly LinkedList<(uint WorldId, T Store)> order = new();

    public WorldStoreSet(int capacity, Func<uint, T> factory) {
        if (capacity < 1)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        this.capacity = capacity;
        this.factory = factory;
    }

    /// <param name="evictedWorldId">這次因為超過上限被丟掉的世界；沒有則 null。</param>
    public T GetOrCreate(uint worldId, out uint? evictedWorldId) {
        evictedWorldId = null;
        lock (gate) {
            for (var node = order.First; node != null; node = node.Next) {
                if (node.Value.WorldId != worldId)
                    continue;
                order.Remove(node);
                order.AddFirst(node);
                return node.Value.Store;
            }

            var store = factory(worldId);
            order.AddFirst((worldId, store));
            if (order.Count > capacity) {
                evictedWorldId = order.Last!.Value.WorldId;
                order.RemoveLast();
            }

            return store;
        }
    }

    public uint[] WorldIds() {
        lock (gate) {
            var ids = new uint[order.Count];
            var i = 0;
            foreach (var entry in order)
                ids[i++] = entry.WorldId;
            return ids;
        }
    }
}

/// <summary>
/// 目前查價用哪個世界的狀態。<c>follow</c>＝「使用目前世界」；關著時第一次選定後就固定，行為與舊版相同。
/// 換世界只換 <see cref="Store"/> 指向的狀態：呼叫端已經抓在手上的舊狀態不受影響，所以進行中的查詢結果仍存回舊世界。
/// </summary>
internal sealed class WorldFollower<T> where T : class {
    internal readonly record struct Change(uint? From, uint To, uint? Evicted);

    private sealed record Tracked(uint WorldId, T Store);

    private readonly WorldStoreSet<T> stores;
    private volatile Tracked? tracked;

    public WorldFollower(WorldStoreSet<T> stores) => this.stores = stores;

    public T? Store => tracked?.Store;

    public uint? WorldId => tracked?.WorldId;

    /// <summary>只在單一執行緒（框架執行緒）呼叫。世界 id 0＝讀不到，一律不動。</summary>
    /// <returns>這次真的換了世界（含第一次選定）才回傳；否則 null。</returns>
    public Change? Update(bool follow, uint currentWorldId, uint homeWorldId) {
        var now = tracked;
        var target = now == null ? (follow ? currentWorldId : homeWorldId) : (follow ? currentWorldId : now.WorldId);
        if (target == 0 || target == now?.WorldId)
            return null;
        var store = stores.GetOrCreate(target, out var evicted);
        tracked = new Tracked(target, store);
        return new Change(now?.WorldId, target, evicted);
    }
}

/// <summary>對 Universalis 的請求量計數，每小時吐一行彙總（整小時沒有任何動靜就不吐）。</summary>
internal sealed class UniversalisStats {
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private readonly object flushGate = new();
    private DateTime windowStart;

    private int aggregatedRequests, overviewRequests, itemsRequested, failures;
    private int hoverCacheHits, prefetchCacheHits, cooldownSkips, breakerOpens, multiModeSkips, hubPublished, prefetchDeferrals;
    private int sentRepeat, sentFirst;
    private int slowAggregated, slowOverview, tooltipUpdates;
    private int peekHits, peekFullBatches, peekFailures;
    private long slowestMs;

    /// <summary>單次請求（含下載本文）超過這個時間就記一筆；用來決定 HttpClient 逾時該設多短。</summary>
    public static readonly TimeSpan SlowRequest = TimeSpan.FromSeconds(20);
    private readonly int[] sourceItems = new int[Enum.GetValues<FetchSource>().Length];

    public UniversalisStats(DateTime now) => windowStart = now;

    public void AggregatedRequest(int items) {
        Interlocked.Increment(ref aggregatedRequests);
        Interlocked.Add(ref itemsRequested, items);
    }

    public void OverviewRequest() => Interlocked.Increment(ref overviewRequests);
    public void Failure() => Interlocked.Increment(ref failures);
    public void HoverCacheHit() => Interlocked.Increment(ref hoverCacheHits);
    public void PrefetchCacheHit() => Interlocked.Increment(ref prefetchCacheHits);
    public void CooldownSkip() => Interlocked.Increment(ref cooldownSkips);
    public void BreakerOpened() => Interlocked.Increment(ref breakerOpens);
    public void MultiModeSkip() => Interlocked.Increment(ref multiModeSkips);
    public void HubPublished() => Interlocked.Increment(ref hubPublished);
    public void PrefetchDeferred() => Interlocked.Increment(ref prefetchDeferrals);
    public void Queued(FetchSource source, int items) => Interlocked.Add(ref sourceItems[(int)source], items);

    /// <summary>一批送出時，這次載入內已經查過（<paramref name="repeat"/>）與第一次查（<paramref name="first"/>）的件數。</summary>
    public void Sent(int repeat, int first) {
        Interlocked.Add(ref sentRepeat, repeat);
        Interlocked.Add(ref sentFirst, first);
    }

    /// <summary>共用表命中 <paramref name="items"/> 件；<paramref name="wholeBatch"/>＝這批整批沒送 aggregated。</summary>
    public void PeekHit(int items, bool wholeBatch) {
        Interlocked.Add(ref peekHits, items);
        if (wholeBatch)
            Interlocked.Increment(ref peekFullBatches);
    }

    public void PeekFailed() => Interlocked.Increment(ref peekFailures);

    /// <summary>提示視窗每更新一次（ItemDetail PostRequestedUpdate）；量它是不是接近每幀，再決定要不要快取組好的文字。</summary>
    public void TooltipUpdate() => Interlocked.Increment(ref tooltipUpdates);

    public void RequestTook(TimeSpan elapsed, bool overview) {
        if (elapsed < SlowRequest)
            return;
        Interlocked.Increment(ref overview ? ref slowOverview : ref slowAggregated);
        var ms = (long)elapsed.TotalMilliseconds;
        long seen;
        while ((seen = Interlocked.Read(ref slowestMs)) < ms && Interlocked.CompareExchange(ref slowestMs, ms, seen) != seen) {
        }
    }

    /// <summary>滿一小時（或 <paramref name="force"/>）就回傳彙總行並歸零；否則回 null。</summary>
    /// <remarks>新欄位只往行尾加：已有腳本照字樣解析前面那段。「滑鼠」件數含 Alt。</remarks>
    public string? TryFlush(DateTime now, bool force = false) {
        int agg, ov, items, fail, hoverHit, prefetchHit, cooldown, opens, multi, published, deferred, repeat, first, slowAgg, slowOv, tooltips;
        int pHits, pFull, pFail;
        long slowest;
        int[] sources;
        TimeSpan elapsed;
        lock (flushGate) {
            elapsed = now - windowStart;
            if (!force && elapsed < Interval)
                return null;
            windowStart = now;
            agg = Interlocked.Exchange(ref aggregatedRequests, 0);
            ov = Interlocked.Exchange(ref overviewRequests, 0);
            items = Interlocked.Exchange(ref itemsRequested, 0);
            fail = Interlocked.Exchange(ref failures, 0);
            hoverHit = Interlocked.Exchange(ref hoverCacheHits, 0);
            prefetchHit = Interlocked.Exchange(ref prefetchCacheHits, 0);
            cooldown = Interlocked.Exchange(ref cooldownSkips, 0);
            opens = Interlocked.Exchange(ref breakerOpens, 0);
            multi = Interlocked.Exchange(ref multiModeSkips, 0);
            published = Interlocked.Exchange(ref hubPublished, 0);
            deferred = Interlocked.Exchange(ref prefetchDeferrals, 0);
            repeat = Interlocked.Exchange(ref sentRepeat, 0);
            first = Interlocked.Exchange(ref sentFirst, 0);
            slowAgg = Interlocked.Exchange(ref slowAggregated, 0);
            slowOv = Interlocked.Exchange(ref slowOverview, 0);
            slowest = Interlocked.Exchange(ref slowestMs, 0);
            tooltips = Interlocked.Exchange(ref tooltipUpdates, 0);
            pHits = Interlocked.Exchange(ref peekHits, 0);
            pFull = Interlocked.Exchange(ref peekFullBatches, 0);
            pFail = Interlocked.Exchange(ref peekFailures, 0);
            sources = new int[sourceItems.Length];
            for (var i = 0; i < sources.Length; i++)
                sources[i] = Interlocked.Exchange(ref sourceItems[i], 0);
        }

        var anySource = false;
        foreach (var s in sources)
            anySource |= s != 0;
        if (agg + ov + fail + hoverHit + prefetchHit + cooldown + opens + multi + published + deferred + repeat + first + slowAgg + slowOv + tooltips + pHits + pFull + pFail == 0 && !anySource)
            return null;

        var sb = new StringBuilder("[PriceInsight] Universalis ");
        sb.Append(elapsed >= Interval ? "本小時" : $"近 {Math.Max(1, (int)elapsed.TotalMinutes)} 分");
        sb.Append($"：aggregated {agg} 次／v3 {ov} 次、道具 {items} 件、快取命中 滑鼠 {hoverHit}／預取 {prefetchHit} 件");
        sb.Append($"、觸發來源 登入 {sources[(int)FetchSource.Login]}／背包 {sources[(int)FetchSource.Inventory]}");
        sb.Append($"／鞍囊 {sources[(int)FetchSource.Saddlebag]}／僱員 {sources[(int)FetchSource.Retainer]}");
        sb.Append($"／滑鼠 {sources[(int)FetchSource.Hover] + sources[(int)FetchSource.Alt]} 件");
        sb.Append($"、失敗 {fail}、失敗冷卻中略過 {cooldown} 件、連續失敗暫停 {opens} 次、因多角色模式跳過預取 {multi} 次");
        sb.Append($"、發布到 TCToolbox {published} 批、因 Universalis 不穩延後預取 {deferred} 次");
        sb.Append($"、其中 Alt 重整排入 {sources[(int)FetchSource.Alt]} 件、送出時這次載入已查過 {repeat} 件／首次 {first} 件");
        sb.Append($"、單次請求 {SlowRequest.TotalSeconds:F0} 秒以上 aggregated {slowAgg} 次／v3 {slowOv} 次（最慢 {slowest / 1000} 秒）");
        sb.Append($"、提示視窗更新 {tooltips} 次");
        sb.Append($"、TCToolbox 共用表命中 {pHits} 件、整批免送 aggregated {pFull} 批、共用表讀取失敗 {pFail} 次");
        return sb.ToString();
    }
}
