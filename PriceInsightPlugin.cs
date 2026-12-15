using System;
using System.Collections.Generic;
using System.Reflection;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Command;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace PriceInsight;

public class PriceInsightPlugin : IDalamudPlugin {
    public Configuration Configuration { get; }
    public ItemPriceTooltip ItemPriceTooltip { get; }
    public Hooks Hooks { get; }
    public ItemPriceLookup ItemPriceLookup { get; private set; }
    public UniversalisClientV2 UniversalisClientV2 { get; }

    /// <summary>TCToolbox 共用 Universalis 狀態（發布、回報、背景暫停）；TCToolbox 不在時每個呼叫都是空操作。</summary>
    internal TcUniversalisHubClient UniversalisHub { get; }

    /// <summary>Marketbuddy 被動市場快取的讀取端(沒裝時每次查詢一律靜默回 null)。</summary>
    internal MarketbuddyBridge MarketbuddyBridge { get; }

    public ItemConversions ItemConversions { get; } = new();

    public SaleTax SaleTax { get; } = new();

    /// <summary>How many worlds keep their price cache across logouts.</summary>
    internal const int KeptWorlds = 3;

    // Constructed before ItemPriceLookup: its queue thread touches both right away.
    internal UniversalisStats Stats { get; } = new(DateTime.Now);
    internal WorldStoreSet<ItemPriceLookup.WorldPriceStore> WorldStores { get; } = new(KeptWorlds, id => new ItemPriceLookup.WorldPriceStore(id));

    // Read-only: only this one state is ever asked of AutoRetainer, nothing that changes its behaviour.
    private readonly ICallGateSubscriber<bool> arMultiModeEnabled;
    private bool arMultiModeErrorLogged;

    private readonly ConfigUI configUi;

    public PriceInsightPlugin(IDalamudPluginInterface pluginInterface) {
        Service.Initialize(pluginInterface);
        Localization.Init(pluginInterface.AssemblyLocation.DirectoryName);

        Configuration = Configuration.Get(pluginInterface);

        UniversalisHub = TcUniversalisHubClient.Create(pluginInterface, "PriceInsight", msg => Service.PluginLog.Information(msg));
        UniversalisClientV2 = new UniversalisClientV2(Stats, UniversalisHub,
            TcUniversalisHubPeek.Create(pluginInterface, "PriceInsight", msg => Service.PluginLog.Information(msg)));
        arMultiModeEnabled = pluginInterface.GetIpcSubscriber<bool>("AutoRetainer.GetMultiModeEnabled");
        // 🔴 必須排在 ItemPriceTooltip 之前:提示視窗一被畫就會用到它。
        //    建構子只是把 CallGate 的訂閱物件拿到手,不會去呼叫 Marketbuddy。
        MarketbuddyBridge = new MarketbuddyBridge(pluginInterface);
        ItemPriceLookup = new ItemPriceLookup(this);
        ItemPriceTooltip = new ItemPriceTooltip(this);
        Hooks = new Hooks(this);
        configUi = new ConfigUI(this);

        Service.CommandManager.AddHandler("/priceinsight", new CommandInfo((_, _) => OpenConfigUI()) { HelpMessage = "Price Insight Configuration Menu".Loc() });

        Service.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, ["Inventory", "InventoryLarge", "InventoryExpansion"], HandleInventoryUpdate);
        Service.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, "InventoryBuddy", HandleSaddlebagOpen);
        Service.AddonLifecycle.RegisterListener(AddonEvent.PreSetup,  ["InventoryRetainer", "InventoryRetainerLarge"], HandleRetainerOpen);

        pluginInterface.UiBuilder.Draw += () => configUi.Draw();
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUI;
        Service.ClientState.Logout += ResetSession;
        Service.ClientState.Login += ClientOnLogin;
        Service.ClientState.TerritoryChanged += ClientOnTerritoryChanged;
        Service.Framework.Update += OnFrameworkUpdate;
        Service.MarketBoard.OfferingsReceived += MarketBoardOnOfferingsReceived;
        Service.MarketBoard.HistoryReceived += MarketBoardOnHistoryReceived;
        Service.MarketBoard.TaxRatesReceived += MarketBoardOnTaxRatesReceived;
    }

    private void MarketBoardOnTaxRatesReceived(IMarketTaxRates rates) {
        try {
            uint[] towns = [rates.LimsaLominsaTax, rates.GridaniaTax, rates.UldahTax, rates.IshgardTax,
                rates.KuganeTax, rates.CrystariumTax, rates.SharlayanTax, rates.TuliyollalTax];
            var accepted = SaleTax.Accept(towns, rates.ValidUntil, DateTime.UtcNow);
            Service.PluginLog.Information($"[PriceInsight] 收到市場稅率 {string.Join('/', towns)}%（有效到 {rates.ValidUntil:u}）：{(accepted ? "提示視窗的稅後估算改用各城最高值" : "數值不合理，不採用，維持 5%")}");
        } catch (Exception e) {
            Service.PluginLog.Error(e, "Failed to apply market tax rates");
        }
    }

    private void MarketBoardOnOfferingsReceived(IMarketBoardCurrentOfferings currentOfferings) {
        try {
            ItemPriceLookup.ApplyMarketBoardOfferings(currentOfferings);
        } catch (Exception e) {
            Service.PluginLog.Error(e, "Failed to apply market board offerings to the price cache");
        }
    }

    private void MarketBoardOnHistoryReceived(IMarketBoardHistory history) {
        try {
            ItemPriceLookup.ApplyMarketBoardHistory(history);
        } catch (Exception e) {
            Service.PluginLog.Error(e, "Failed to apply market board history to the price cache");
        }
    }

    private void ClientOnLogin() {
        CheckInventories(FetchSource.Login, InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4);
    }

    // 換區事件來自封包處理（不在框架更新內、角色資料可能還沒更新）：只立旗標，下一個框架更新才讀目前世界。
    // 漏接也無妨：每次查價前 CheckReady 還會再比對一次。
    private volatile bool worldCheckPending;

    private void ClientOnTerritoryChanged(ushort territoryId) => worldCheckPending = true;

    private void OnFrameworkUpdate(IFramework framework) {
        if (!worldCheckPending)
            return;
        try {
            if (!Configuration.UseCurrentWorld)
                worldCheckPending = false;
            else if (Service.ObjectTable.LocalPlayer != null) {
                worldCheckPending = false;
                ItemPriceLookup.CheckReady();
            }
        } catch (Exception e) {
            worldCheckPending = false;
            Service.PluginLog.Error(e, "Failed to follow the current world");
        }
    }

    private DateTime lastCheckInventory = DateTime.MinValue;
    private void HandleInventoryUpdate(AddonEvent type, AddonArgs args) {
        if ((DateTime.Now - lastCheckInventory).TotalMinutes < 1) return;
        CheckInventories(FetchSource.Inventory, InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4);
        lastCheckInventory = DateTime.Now;
    }

    private DateTime lastCheckSaddlebag = DateTime.MinValue;
    private void HandleSaddlebagOpen(AddonEvent type, AddonArgs args) {
        if ((DateTime.Now - lastCheckSaddlebag).TotalSeconds < 30) return;
        CheckInventories(FetchSource.Saddlebag, InventoryType.SaddleBag1, InventoryType.SaddleBag2, InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2);
        lastCheckSaddlebag = DateTime.Now;
    }

    private DateTime lastCheckRetainer = DateTime.MinValue;
    private void HandleRetainerOpen(AddonEvent type, AddonArgs args) {
        if ((DateTime.Now - lastCheckRetainer).TotalSeconds < 5) return;
        CheckInventories(FetchSource.Retainer, InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4,
            InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7);
        lastCheckRetainer = DateTime.Now;
    }

    /// <summary>
    /// Ends the lookup session (in-flight lookups cancelled, world picked again on next use). Cached
    /// prices stay in <see cref="WorldStores"/>; they are per world, so they stay correct for whoever logs in next.
    /// </summary>
    public void ResetSession(int type = 0, int code = 0) {
        var ipl = ItemPriceLookup;
        ItemPriceLookup = new ItemPriceLookup(this);
        ipl.Dispose();
    }

    /// <summary>AutoRetainer multi mode on/off; null when it cannot be asked (treated as off). Framework thread only.</summary>
    private bool? QueryAutoRetainerMultiMode() {
        try {
            return arMultiModeEnabled.HasFunction ? arMultiModeEnabled.InvokeFunc() : null;
        } catch (Exception e) when (e is IpcError or TargetInvocationException or InvalidCastException) {
            if (!arMultiModeErrorLogged) {
                arMultiModeErrorLogged = true;
                Service.PluginLog.Information($"[PriceInsight] 讀不到 AutoRetainer 多角色模式狀態（{e.GetType().Name}），照常預先擷取價格。");
            }
            return null;
        }
    }

    private void CheckInventories(FetchSource source, params InventoryType[] inventoriesToScan) {
        if (Service.PlayerState.ContentId == 0 || !ItemPriceLookup.CheckReady())
            return;
        if (!Configuration.PrefetchInventory)
            return;
        // Asked only when the option is on, so turning it off never touches the IPC.
        var multiMode = Configuration.SkipPrefetchDuringMultiMode ? QueryAutoRetainerMultiMode() : null;
        if (!PrefetchPolicy.ShouldPrefetch(Configuration.PrefetchInventory, Configuration.SkipPrefetchDuringMultiMode, multiMode)) {
            Stats.MultiModeSkip();
            Service.PluginLog.Debug($"Prefetch: skipped {source} (AutoRetainer multi mode)");
            return;
        }
        Service.PluginLog.Debug($"Prefetch: checking {inventoriesToScan.Length} inventories");
        try {
            var items = new HashSet<uint>();
            unsafe {
                var manager = InventoryManager.Instance();
                foreach (var inv in inventoriesToScan) {
                    var container = manager->GetInventoryContainer(inv);
                    if (container == null || !container->IsLoaded)
                        continue;
                    for (var i = 0; i < container->Size; i++) {
                        var item = &container->Items[i];
                        var itemId = item->ItemId;
                        if (itemId == 0)
                            continue;
                        if (Configuration.ShowConvertedItemPrices && ItemConversions.TryGet(itemId, out var conversion))
                            itemId = conversion.TargetItemId;
                        items.Add(itemId);
                    }
                }
            }

            if (items.Count > 0) {
                Service.PluginLog.Debug($"Prefetch: queueing {items.Count} items");
                ItemPriceLookup.Fetch(items, source);
            }
        } catch (Exception e) {
            Service.PluginLog.Error(e, "Failed to process update");
        }
    }

    private void OpenConfigUI() {
        configUi.SettingsVisible = true;
    }

    // Each step on its own so one throwing cannot skip the rest; above all the node cleanup must run.
    // Lookups are cancelled before the nodes are removed, so no finished lookup can put them back.
    public void Dispose() {
        DisposeStep("events", () => {
            Service.CommandManager.RemoveHandler("/priceinsight");
            Service.ClientState.Logout -= ResetSession;
            Service.ClientState.Login -= ClientOnLogin;
            Service.ClientState.TerritoryChanged -= ClientOnTerritoryChanged;
            Service.Framework.Update -= OnFrameworkUpdate;
            Service.MarketBoard.OfferingsReceived -= MarketBoardOnOfferingsReceived;
            Service.MarketBoard.HistoryReceived -= MarketBoardOnHistoryReceived;
            Service.MarketBoard.TaxRatesReceived -= MarketBoardOnTaxRatesReceived;
        });
        DisposeStep(nameof(ItemPriceLookup), () => ItemPriceLookup.Dispose());
        DisposeStep(nameof(Hooks), () => Hooks.Dispose());
        DisposeStep(nameof(ItemPriceTooltip), () => ItemPriceTooltip.Dispose());
        DisposeStep(nameof(UniversalisClientV2), () => UniversalisClientV2.Dispose());
        DisposeStep(nameof(configUi), () => configUi.Dispose());
        DisposeStep("stats", () => {
            if (Stats.TryFlush(DateTime.Now, force: true) is { } summary)
                Service.PluginLog.Information(summary + "（卸載前）");
        });
    }

    private static void DisposeStep(string what, Action step) {
        try {
            step();
        } catch (Exception e) {
            Service.PluginLog.Error(e, $"[PriceInsight] 卸載時 {what} 失敗，其餘步驟照常進行");
        }
    }
}
