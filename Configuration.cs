using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;
using Newtonsoft.Json;

namespace PriceInsight;

[Serializable]
public class Configuration : IPluginConfiguration {
    public int Version { get; set; } = 2;

    public bool ShowRegion { get; set; } = false;

    public bool ShowDatacenter { get; set; } = true;

    public bool ShowWorld { get; set; } = true;

    public bool ShowStackSalePrice { get; set; } = false;

    public bool ShowMostRecentPurchase { get; set; } = false;

    public bool ShowMostRecentPurchaseRegion { get; set; } = false;

    public bool ShowMostRecentPurchaseWorld { get; set; } = true;

    public int ShowDailySaleVelocityIn { get; set; } = 1;

    public int ShowAverageSalePriceIn { get; set; } = 0;

    public bool UseCurrentWorld { get; set; } = false;

    public bool RefreshWithAlt { get; set; } = true;

    public bool PrefetchInventory { get; set; } = true;

    /// <summary>AutoRetainer 多角色模式開著時不預先擷取（滑鼠移到道具照常查）。讀不到 AutoRetainer 時照常預取。</summary>
    public bool SkipPrefetchDuringMultiMode { get; set; } = true;

    /// <summary>
    /// 向 Universalis 查價前先用 TCToolbox 共用表裡別的插件剛查過、還夠新的價格（Alt 重整一律照舊查）。
    /// 預設開；舊設定檔沒有這個鍵時吃初始值（Dalamud 用 Newtonsoft 先建預設物件、只填檔裡有的鍵）。TCToolbox 不在時沒有作用。
    /// </summary>
    public bool UseTcToolboxSharedPrices { get; set; } = true;

    public bool ShowAge { get; set; } = true;

    public bool ShowDatacenterOnCrossWorlds { get; set; } = true;

    public bool ShowBothNqAndHq { get; set; } = true;

    /// <summary>
    /// 在提示視窗裡另外列一行 Marketbuddy 看到的真實掛單(本世界、最多 1 小時)。
    /// 預設開啟;Marketbuddy 沒裝時這個選項不會有任何效果。
    /// </summary>
    public bool ShowMarketbuddyListings { get; set; } = true;

    /// <summary>Price unsellable items by what they can be exchanged for (e.g. inspected Skybuilders' materials).</summary>
    public bool ShowConvertedItemPrices { get; set; } = false;

    /// <summary>本服最低價扣掉寄售稅後大約拿多少(稅率取不到即時值時用 5%)。</summary>
    public bool ShowAfterTaxEstimate { get; set; } = true;

    [JsonExtensionData]
    public Dictionary<string, object> AdditionalData { get; set; } = new();

    // the below exist just to make saving less cumbersome

    [NonSerialized] private IDalamudPluginInterface pluginInterface = null!;

    public static Configuration Get(IDalamudPluginInterface pluginInterface) {
        var config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        config.pluginInterface = pluginInterface;
        config.Migrate();
        return config;
    }

    private void Migrate() {
        if (Version < 2) {
            ShowAverageSalePriceIn = Equals(AdditionalData.GetValueOrDefault("ShowAverageSalePrice"), true) ? 1 : 0;
            AdditionalData.Clear();
            Version = 2;
            Save();
        }
    }

    public void Save() {
        pluginInterface.SavePluginConfig(this);
    }
}