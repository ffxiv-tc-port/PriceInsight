#nullable enable
using System;
using System.Threading;
using Dalamud.Plugin;

namespace PriceInsight;

// TcUniversalisHubClient v1：同一份抄在 PriceInsight、Marketbuddy、CriticalCommonLib，改任一份都要跨 repo grep 這個字樣同步。
// 契約：端點名與泛型逐字對 TCToolbox Core/UniversalisHubIpc.cs；對方要改型別會開新名字，這裡不跟著改型別。
// 只從執行緒池呼叫（不在執行緒池上＝不呼叫）；每次呼叫整段 try/catch，失敗後 30 秒內不再試（自帶時間戳，不用共用節流器）。
// 發布與回報都不影響呼叫端自己的成功／失敗判斷；TCToolbox 不在＝什麼都不做，PausedUntilMs 回 0（不暫停）。
internal sealed class TcUniversalisHubClient {
    public const int OutcomeSuccess = 0;
    public const int OutcomeTransient = 1;
    public const int OutcomeRateLimited = 2;

    private const int RequiredApiVersion = 1;
    private const long RetryAfterFailureMs = 30_000;

    // 對方保證暫停到期 ≤ 現在＋10 分鐘；超過的當讀錯、不暫停，別人的錯不能無限期擋住背景查價。
    private const long MaxPauseMs = 10 * 60_000 + 5_000;

    private readonly string caller;
    private readonly Func<bool> available;
    private readonly Func<int> apiVersion;
    private readonly Func<uint, uint[], int, string, long, string, bool> publish;
    private readonly Func<long> health;
    private readonly Func<int, int, string, bool> report;
    private readonly Func<long> clockMs;
    private readonly Func<bool> onThreadPool;
    private readonly Action<string> logInfo;

    private long retryAtMs;
    private int versionOk;
    private int loggedDown;
    private int loggedWrongThread;

    internal TcUniversalisHubClient(string caller, Func<bool> available, Func<int> apiVersion,
        Func<uint, uint[], int, string, long, string, bool> publish, Func<long> health, Func<int, int, string, bool> report,
        Func<long> clockMs, Func<bool> onThreadPool, Action<string> logInfo) {
        this.caller = caller;
        this.available = available;
        this.apiVersion = apiVersion;
        this.publish = publish;
        this.health = health;
        this.report = report;
        this.clockMs = clockMs;
        this.onThreadPool = onThreadPool;
        this.logInfo = logInfo;
    }

    public static TcUniversalisHubClient Create(IDalamudPluginInterface pi, string caller, Action<string> logInfo) {
        var version = pi.GetIpcSubscriber<int>("TCToolbox.Universalis.ApiVersion");
        var pub = pi.GetIpcSubscriber<uint, uint[], int, string, long, string, bool>("TCToolbox.Universalis.Agg.Publish.v1");
        var hp = pi.GetIpcSubscriber<long>("TCToolbox.Universalis.Health.v1");
        var rep = pi.GetIpcSubscriber<int, int, string, bool>("TCToolbox.Universalis.Health.Report.v1");
        return new TcUniversalisHubClient(caller, () => version.HasFunction, version.InvokeFunc,
            pub.InvokeFunc, hp.InvokeFunc, rep.InvokeFunc,
            () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), () => Thread.CurrentThread.IsThreadPoolThread, logInfo);
    }

    /// <summary>交出自己抓到的 aggregated/{世界} 回應；回傳值只供統計。</summary>
    public bool Publish(uint worldId, uint[] requestedIds, int httpStatus, string? body, long fetchedAtUnixMs) =>
        Call(() => publish(worldId, requestedIds, httpStatus, body ?? string.Empty, fetchedAtUnixMs, caller), false);

    /// <summary>outcome：<see cref="OutcomeSuccess"/>、<see cref="OutcomeTransient"/>（5xx／逾時／連線斷）、<see cref="OutcomeRateLimited"/>（429）。</summary>
    public bool Report(int outcome, int retryAfterSec) => Call(() => report(outcome, retryAfterSec, caller), false);

    /// <summary>背景要暫停到的 Unix 毫秒；0＝不暫停（含 TCToolbox 不在、讀到不合理的值）。</summary>
    public long PausedUntilMs() {
        var until = Call(health, 0L);
        var now = clockMs();
        return until > now && until <= now + MaxPauseMs ? until : 0;
    }

    private T Call<T>(Func<T> f, T fallback) {
        try {
            if (!onThreadPool()) {
                if (Interlocked.Exchange(ref loggedWrongThread, 1) == 0)
                    logInfo($"[{caller}] 不在執行緒池上，略過 TCToolbox 共用查價端點（只記這一次）。");
                return fallback;
            }

            if (clockMs() < Interlocked.Read(ref retryAtMs))
                return fallback;
            if (!available()) {
                MarkDown(clockMs(), "TCToolbox 沒有載入");
                return fallback;
            }

            if (Volatile.Read(ref versionOk) == 0) {
                var v = apiVersion();
                if (v < RequiredApiVersion) {
                    MarkDown(clockMs(), $"端點版本 {v}，需要 {RequiredApiVersion} 以上");
                    return fallback;
                }

                Volatile.Write(ref versionOk, 1);
            }

            var result = f();
            Interlocked.Exchange(ref loggedDown, 0);
            return result;
        } catch (Exception e) {
            try {
                MarkDown(clockMs(), e.GetType().Name);
            } catch {
                // 連記錄都失敗就放棄這次；呼叫端照原本流程走。
            }

            return fallback;
        }
    }

    private void MarkDown(long nowMs, string reason) {
        Interlocked.Exchange(ref retryAtMs, nowMs + RetryAfterFailureMs);
        Volatile.Write(ref versionOk, 0);
        if (Interlocked.Exchange(ref loggedDown, 1) == 0)
            logInfo($"[{caller}] TCToolbox 共用查價端點無法使用（{reason}），照舊自己查價；30 秒後再試，恢復前不再記錄。");
    }
}
