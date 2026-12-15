#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using Dalamud.Plugin;

namespace PriceInsight;

// TcUniversalisHubPeek v1：同一份抄在 PriceInsight、Marketbuddy（只有讀共用表的消費端有這份），改任一份都要跨 repo grep 這個字樣同步。
// 契約：端點名與泛型逐字對 TCToolbox Core/UniversalisHubIpc.cs 的 Agg.Peek.v1；回應＝aggregated 形狀加 tc 欄位。
// 只從執行緒池呼叫；整段 try/catch，任何失敗（不在、型別不符、擲例外、JSON 壞、tc.error、世界不符）都回 null＝照舊自己查，之後 30 秒內不再試。
// 新鮮度只用 tc.fetchedAt 算（年齡＝現在減取得時間），不用收到回應的時間；一次最多 MaxItems 件，其餘一律當沒命中。
internal sealed class TcUniversalisHubPeek {
    public const int MaxItems = 100;

    private const int RequiredApiVersion = 1;
    private const long RetryAfterFailureMs = 30_000;

    // 提供端允許取得時間比現在晚 1 分鐘以內（時鐘微調）；超過的當壞資料。
    private const long MaxFutureSkewMs = 60_000;

    private readonly string caller;
    private readonly Func<bool> available;
    private readonly Func<int> apiVersion;
    private readonly Func<uint, uint[], long, string, string> peek;
    private readonly Func<long> clockMs;
    private readonly Func<bool> onThreadPool;
    private readonly Action<string> logInfo;

    private long retryAtMs;
    private int versionOk;
    private int loggedDown;
    private int loggedWrongThread;

    /// <summary>一次 Peek 的有效命中。<see cref="Body"/> 原樣交給呼叫端自己的 aggregated 反序列化器，只採用 <see cref="FetchedAtMs"/> 裡有的件。</summary>
    internal sealed class Hits {
        public required string Body { get; init; }

        /// <summary>results 裡的命中件 → 取得時間（Unix 毫秒）。</summary>
        public required IReadOnlyDictionary<uint, long> FetchedAtMs { get; init; }

        /// <summary>failedItems 裡的命中件（aggregated 已知解不開）。</summary>
        public required IReadOnlySet<uint> NotListed { get; init; }

        public required long NowMs { get; init; }

        public int Count => FetchedAtMs.Count + NotListed.Count;

        public bool Contains(uint itemId) => FetchedAtMs.ContainsKey(itemId) || NotListed.Contains(itemId);

        /// <summary>資料年齡（毫秒，不小於 0）；不是命中件回 -1。</summary>
        public long AgeMs(uint itemId) => FetchedAtMs.TryGetValue(itemId, out var at) ? Math.Max(0, NowMs - at) : -1;
    }

    internal TcUniversalisHubPeek(string caller, Func<bool> available, Func<int> apiVersion, Func<uint, uint[], long, string, string> peek,
        Func<long> clockMs, Func<bool> onThreadPool, Action<string> logInfo) {
        this.caller = caller;
        this.available = available;
        this.apiVersion = apiVersion;
        this.peek = peek;
        this.clockMs = clockMs;
        this.onThreadPool = onThreadPool;
        this.logInfo = logInfo;
    }

    public static TcUniversalisHubPeek Create(IDalamudPluginInterface pi, string caller, Action<string> logInfo) {
        var version = pi.GetIpcSubscriber<int>("TCToolbox.Universalis.ApiVersion");
        var peek = pi.GetIpcSubscriber<uint, uint[], long, string, string>("TCToolbox.Universalis.Agg.Peek.v1");
        return new TcUniversalisHubPeek(caller, () => version.HasFunction, version.InvokeFunc, peek.InvokeFunc,
            () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), () => Thread.CurrentThread.IsThreadPoolThread, logInfo);
    }

    /// <summary>只查 TCToolbox 共用表；不連網。年齡 ≥ <paramref name="maxAgeMs"/> 的不算命中。</summary>
    /// <param name="failed">這次真的試了而失敗（供統計）；退避中、不在執行緒池上、沒有要問的件都是 false。</param>
    /// <returns>null＝讀不到（呼叫端照舊全部自己查）；否則是有效命中（可能 0 件）。</returns>
    public Hits? Peek(uint worldId, IReadOnlyCollection<uint> itemIds, long maxAgeMs, out bool failed) {
        failed = false;
        try {
            if (worldId == 0 || itemIds.Count == 0 || maxAgeMs <= 0)
                return null;
            if (!onThreadPool()) {
                if (Interlocked.Exchange(ref loggedWrongThread, 1) == 0)
                    logInfo($"[{caller}] 不在執行緒池上，略過 TCToolbox 共用查價表（只記這一次）。");
                return null;
            }

            if (clockMs() < Interlocked.Read(ref retryAtMs))
                return null;

            var asked = new List<uint>(Math.Min(itemIds.Count, MaxItems));
            var askedSet = new HashSet<uint>();
            foreach (var id in itemIds) {
                if (asked.Count >= MaxItems)
                    break;
                if (id != 0 && askedSet.Add(id))
                    asked.Add(id);
            }

            if (asked.Count == 0)
                return null;

            if (!available()) {
                failed = true;
                MarkDown("TCToolbox 沒有載入");
                return null;
            }

            if (Volatile.Read(ref versionOk) == 0) {
                var v = apiVersion();
                if (v < RequiredApiVersion) {
                    failed = true;
                    MarkDown($"端點版本 {v}，需要 {RequiredApiVersion} 以上");
                    return null;
                }

                Volatile.Write(ref versionOk, 1);
            }

            var body = peek(worldId, asked.ToArray(), maxAgeMs, caller);
            var hits = Parse(body, worldId, askedSet, maxAgeMs, clockMs(), out var why);
            if (hits == null) {
                failed = true;
                MarkDown(why);
                return null;
            }

            Interlocked.Exchange(ref loggedDown, 0);
            return hits;
        } catch (Exception e) {
            failed = true;
            try {
                MarkDown(e.GetType().Name);
            } catch {
                // 連記錄都失敗就放棄這次；呼叫端照原本流程走。
            }

            return null;
        }
    }

    private static Hits? Parse(string? body, uint worldId, HashSet<uint> asked, long maxAgeMs, long nowMs, out string why) {
        why = "回應形狀不對";
        if (string.IsNullOrEmpty(body))
            return null;
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("tc", out var tc) || tc.ValueKind != JsonValueKind.Object)
            return null;
        if (tc.TryGetProperty("error", out var error)) {
            why = "tc.error " + (error.ValueKind == JsonValueKind.String ? error.GetString() : error.ValueKind.ToString());
            return null;
        }

        if (!tc.TryGetProperty("v", out var v) || !v.TryGetInt32(out var version) || version != 1) {
            why = "tc.v 不是 1";
            return null;
        }

        if (!tc.TryGetProperty("world", out var w) || !w.TryGetUInt32(out var world) || world != worldId) {
            why = "tc.world 與查詢的世界不符";
            return null;
        }

        if (!tc.TryGetProperty("fetchedAt", out var fetchedAt) || fetchedAt.ValueKind != JsonValueKind.Object)
            return null;

        bool Fresh(uint id, out long at) {
            at = 0;
            return fetchedAt.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var a) && a.TryGetInt64(out at)
                && at <= nowMs + MaxFutureSkewMs && nowMs - at < maxAgeMs;
        }

        var found = new Dictionary<uint, long>();
        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array) {
            foreach (var r in results.EnumerateArray()) {
                if (r.ValueKind == JsonValueKind.Object && r.TryGetProperty("itemId", out var idElement) && idElement.TryGetUInt32(out var id)
                    && asked.Contains(id) && Fresh(id, out var at))
                    found[id] = at;
            }
        }

        var notListed = new HashSet<uint>();
        if (root.TryGetProperty("failedItems", out var failedItems) && failedItems.ValueKind == JsonValueKind.Array) {
            foreach (var f in failedItems.EnumerateArray()) {
                if (f.TryGetUInt32(out var id) && asked.Contains(id) && !found.ContainsKey(id) && Fresh(id, out _))
                    notListed.Add(id);
            }
        }

        return new Hits { Body = body, FetchedAtMs = found, NotListed = notListed, NowMs = nowMs };
    }

    private void MarkDown(string reason) {
        Interlocked.Exchange(ref retryAtMs, clockMs() + RetryAfterFailureMs);
        Volatile.Write(ref versionOk, 0);
        if (Interlocked.Exchange(ref loggedDown, 1) == 0)
            logInfo($"[{caller}] 讀不到 TCToolbox 共用查價表（{reason}），照舊自己向 Universalis 查價；30 秒後再試，恢復前不再記錄。");
    }
}
