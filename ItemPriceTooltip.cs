using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace PriceInsight;

public class ItemPriceTooltip(PriceInsightPlugin plugin) : IDisposable {
    private const int NodeId = 32612;
    private const char HQIcon = '';
    private const char GilIcon = '';
    private const ushort ConversionColor = 31;
    // Marketbuddy 板上實價那一行的標籤與符合品質的價格用淺綠,跟 Universalis 的金色價格分開。
    private const ushort MarketbuddyColor = 43;
    // ItemDetail.uld 的道具說明文字節點;價格行字級抄它,讀不到就用下面兩個建立時的原值。
    private const uint DescriptionNodeId = 42;
    private const byte DefaultFontSize = 12;
    private const byte DefaultLineSpacing = 18;

    public int? LastItemQuantity;

    // Set first thing in Dispose; every entry point that touches the ItemDetail nodes checks it.
    private volatile bool disposed;

    // Alt edge-trigger state: refresh fires once when alt goes down (or when a new item is
    // hovered with alt already held), never continuously while alt stays held.
    private bool altWasHeld;
    private ulong lastEvaluatedItem;

    private static readonly CultureInfo FormatProvider = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator == "\u2009"
        ? CultureInfo.InvariantCulture
        : CultureInfo.CurrentCulture;

    /// <summary>
    /// Resolves the two sibling nodes that mirror the tooltip window height.
    /// Returns false when any link in the chain is missing.
    /// </summary>
    /// <remarks>itemTooltip->WindowNode->Component->UldManager.RootNode->PrevSiblingNode 是一條四層裸鏈,
    /// 任何一層是 null 都會解參考,而 AtkResNode.SetHeight 是 [MemberFunction]
    /// 原生呼叫、對 null 呼叫即 AccessViolationException —— 那在 .NET Core 屬於
    /// corrupted-state exception,try/catch 完全攔不到。
    /// 失敗時的行為是「不調整高度」,提示視窗版面會不對但不會崩。
    /// </remarks>
    private static unsafe bool TryGetWindowHeightNodes(AtkUnitBase* itemTooltip, out AtkComponentNode* windowNode,
        out AtkResNode* rootNode, out AtkResNode* prevSiblingNode) {
        windowNode = null;
        rootNode = null;
        prevSiblingNode = null;

        if (itemTooltip == null)
            return false;

        windowNode = itemTooltip->WindowNode;
        if (windowNode == null)
            return false;

        var component = windowNode->Component;
        if (component == null)
            return false;

        rootNode = component->UldManager.RootNode;
        if (rootNode == null)
            return false;

        prevSiblingNode = rootNode->PrevSiblingNode;
        return prevSiblingNode != null;
    }

    // ItemDetail.uld node ids this file depends on (2 = insert point, 44 = text style source). A game update
    // can renumber them; the price line then silently disappears, so say so once per load.
    private const uint InsertNodeId = 2;
    private const uint StyleNodeId = 44;
    private static int insertNodeMissingLogged, styleNodeMissingLogged;

    private static void WarnNodeMissingOnce(ref int logged, uint nodeId) {
        if (Interlocked.Exchange(ref logged, 1) == 0)
            Service.PluginLog.Warning($"[PriceInsight] 道具提示視窗找不到節點 {nodeId}（遊戲改版後可能改了編號，需要更新）：價格行暫時不會顯示");
    }

    public static unsafe void RestoreToNormal(AtkUnitBase* itemTooltip) {
        if (itemTooltip == null || itemTooltip->UldManager.NodeList == null)
            return;
        for (var i = 0; i < itemTooltip->UldManager.NodeListCount; i++) {
            var n = itemTooltip->UldManager.NodeList[i];
            if (n == null || n->NodeId != NodeId || !n->IsVisible())
                continue;
            n->ToggleVisibility(false);
            var insertNode = itemTooltip->GetNodeById(InsertNodeId);
            if (insertNode == null) {
                WarnNodeMissingOnce(ref insertNodeMissingLogged, InsertNodeId);
                return;
            }
            if (!TryGetWindowHeightNodes(itemTooltip, out var windowNode, out var rootNode, out var prevSiblingNode))
                return;
            windowNode->AtkResNode.SetHeight((ushort)(windowNode->AtkResNode.Height - n->Height - 4));
            rootNode->SetHeight(windowNode->AtkResNode.Height);
            prevSiblingNode->SetHeight(windowNode->AtkResNode.Height);
            insertNode->SetYFloat(insertNode->Y - n->Height - 4);
            break;
        }
    }

    public unsafe void OnItemTooltip(AtkUnitBase* itemTooltip) {
        if (disposed)
            return;
        plugin.Stats.TooltipUpdate();
        var hoveredItem = Service.GameGui.HoveredItem;
        var altHeld = plugin.Configuration.RefreshWithAlt && Service.KeyState[VirtualKey.MENU];
        var refresh = altHeld && (!altWasHeld || lastEvaluatedItem != hoveredItem);
        altWasHeld = altHeld;
        lastEvaluatedItem = hoveredItem;
        var (itemId, conversion) = ResolveHovered(hoveredItem);
        var (marketBoardData, lookupState) = plugin.ItemPriceLookup.Get(itemId, refresh);
        var payloads = ParseMbData(itemId, itemId >= 500000, marketBoardData, lookupState, conversion);
        UpdateItemTooltip(itemTooltip, payloads);
    }

    // Swaps an unsellable hovered item for the item it can be exchanged for, when enabled.
    private (ulong ItemId, ItemConversion? Conversion) ResolveHovered(ulong hoveredItem) {
        if (plugin.Configuration.ShowConvertedItemPrices && hoveredItem < 500000 && plugin.ItemConversions.TryGet((uint)hoveredItem, out var conversion))
            return (conversion.TargetItemId, conversion);
        return (hoveredItem, null);
    }

    private unsafe void UpdateItemTooltip(AtkUnitBase* itemTooltip, List<Payload> payloads) {
        if (disposed || payloads.Count == 0) {
            return;
        }

        // 先確定整條高度調整鏈都在,再開始改任何東西。
        // 這樣失敗時是「這次不顯示價格」,而不是改到一半、讓 RestoreToNormal 反向補償出錯位。
        if (itemTooltip == null || itemTooltip->UldManager.NodeList == null || itemTooltip->RootNode == null)
            return;
        if (!TryGetWindowHeightNodes(itemTooltip, out var windowNode, out var windowRootNode, out var windowPrevSiblingNode))
            return;

        AtkTextNode* priceNode = null;
        for (var i = 0; i < itemTooltip->UldManager.NodeListCount; i++) {
            var node = itemTooltip->UldManager.NodeList[i];
            if (node == null || node->NodeId != NodeId)
                continue;
            priceNode = (AtkTextNode*)node;
            break;
        }

        var insertNode = itemTooltip->GetNodeById(InsertNodeId);
        if (insertNode == null) {
            WarnNodeMissingOnce(ref insertNodeMissingLogged, InsertNodeId);
            return;
        }
        if (priceNode == null) {
            var baseNode = itemTooltip->GetTextNodeById(StyleNodeId);
            if (baseNode == null) {
                WarnNodeMissingOnce(ref styleNodeMissingLogged, StyleNodeId);
                return;
            }
            priceNode = IMemorySpace.GetUISpace()->Create<AtkTextNode>();
            priceNode->AtkResNode.Type = NodeType.Text;
            priceNode->AtkResNode.NodeId = NodeId;
            priceNode->AtkResNode.NodeFlags = NodeFlags.AnchorLeft | NodeFlags.AnchorTop;
            priceNode->AtkResNode.X = 16;
            priceNode->AtkResNode.Width = 50;
            priceNode->AtkResNode.Color = baseNode->AtkResNode.Color;
            priceNode->TextColor = baseNode->TextColor;
            priceNode->EdgeColor = baseNode->EdgeColor;
            priceNode->LineSpacing = DefaultLineSpacing;
            priceNode->FontSize = DefaultFontSize;
            priceNode->TextFlags = baseNode->TextFlags | TextFlags.MultiLine | TextFlags.AutoAdjustNodeSize;
            var prev = insertNode->PrevSiblingNode;
            priceNode->AtkResNode.ParentNode = insertNode->ParentNode;
            insertNode->PrevSiblingNode = (AtkResNode*)priceNode;
            if (prev != null)
                prev->NextSiblingNode = (AtkResNode*)priceNode;
            priceNode->AtkResNode.PrevSiblingNode = prev;
            priceNode->AtkResNode.NextSiblingNode = insertNode;
            itemTooltip->UldManager.UpdateDrawNodeList();
        }

        MatchDescriptionFont(itemTooltip, priceNode);
        priceNode->AtkResNode.ToggleVisibility(true);
        priceNode->SetText(new SeString(payloads).Encode());
        priceNode->ResizeNodeForCurrentText();
        priceNode->AtkResNode.SetYFloat(windowNode->AtkResNode.Height - 8);
        windowNode->SetHeight((ushort)(windowNode->AtkResNode.Height + priceNode->AtkResNode.Height + 4));
        windowNode->AtkResNode.SetHeight(windowNode->Height);
        windowRootNode->SetHeight(windowNode->Height);
        windowPrevSiblingNode->SetHeight(windowNode->Height);
        itemTooltip->RootNode->SetHeight(windowNode->Height);
        var remainingSpace = ImGuiHelpers.MainViewport.WorkSize.Y - itemTooltip->Y - itemTooltip->GetScaledHeight(true) - 36;
        if (remainingSpace < 0) {
            // 特徵碼對不上時是 null：這次不上移（下緣可能超出畫面）。呼叫 null 函式指標攔不到。
            var setPosition = plugin.Hooks.ItemDetailSetPositionPreservingOriginal;
            if (setPosition != null)
                setPosition(itemTooltip, itemTooltip->X, (short)(itemTooltip->Y + remainingSpace), 1);
        }

        insertNode->SetYFloat(insertNode->Y + priceNode->AtkResNode.Height + 4);
    }

    // 只讀說明節點、只寫自己建的節點;說明節點不在或字級不合理時維持原本的 12／18。
    private static unsafe void MatchDescriptionFont(AtkUnitBase* itemTooltip, AtkTextNode* priceNode) {
        var description = itemTooltip->GetTextNodeById(DescriptionNodeId);
        var (size, spacing) = FontFor(description == null ? (byte)0 : description->FontSize);
        priceNode->FontSize = size;
        priceNode->LineSpacing = spacing;
    }

    internal static (byte Size, byte Spacing) FontFor(byte descriptionSize) {
        if (descriptionSize is < 8 or > 32)
            return (DefaultFontSize, DefaultLineSpacing);
        // 行距照原本 12:18 的比例跟著放大縮小。
        return (descriptionSize, (byte)Math.Round(DefaultLineSpacing * descriptionSize / (double)DefaultFontSize));
    }

    private List<Payload> ParseMbData(ulong fullItemId, bool hq, MarketBoardData? mbData, LookupState lookupState, ItemConversion? conversion) {
        var payloads = ParseMbDataCore(fullItemId, hq, mbData, lookupState, conversion);
        if (conversion != null && payloads.Count > 0) {
            payloads.InsertRange(0, [
                new UIForegroundPayload(ConversionColor),
                new TextPayload("After inspection, ?? of these become 1 ??. Prices below are for that item:".Loc(conversion.AmountRequired, conversion.TargetName) + "\n"),
                new UIForegroundPayload(0),
            ]);
        }

        return payloads;
    }

    private List<Payload> ParseMbDataCore(ulong fullItemId, bool hq, MarketBoardData? mbData, LookupState lookupState, ItemConversion? conversion) {
        var payloads = new List<Payload>();
        if (lookupState == LookupState.NonMarketable)
            return payloads;
        // A stack of the source item only becomes this many of the priced item.
        var stackQuantity = conversion == null ? LastItemQuantity : LastItemQuantity / (int)conversion.AmountRequired;
        // Marketbuddy 手上那份本世界的真實掛單。沒裝／查不到一律是 null,下面每一條分支
        // 都當它不存在照舊跑,所以這條路徑壞掉不會影響原本的 Universalis 顯示。
        var liveBoard = QueryMarketbuddy(fullItemId);
        if (lookupState == LookupState.Faulted && mbData == null) {
            // Universalis 掛了,但本世界的實際掛單還在手上——這正是這條來源最有用的時候。
            if (liveBoard != null) {
                payloads.Add(new TextPayload("Marketboard Price:".Loc()));
                AppendMarketbuddyRow(payloads, hq, liveBoard);
                payloads.Add(new TextPayload("\n"));
            }

            payloads.Add(new UIForegroundPayload(20));
            payloads.Add(new IconPayload(BitmapFontIcon.Warning));
            payloads.Add(new TextPayload(" " + "Failed to obtain marketboard info.\n        The Universalis API is likely experiencing issues.\n        Please be patient or check the Universalis discord.\n        Press alt to retry or check the /xllog.".Loc()));
            payloads.Add(new UIForegroundPayload(0));
        } else if (mbData == null) {
            // 還在等 Universalis 的時候先把本世界的實際掛單放上去:「為了確認現價再開一次
            // 市場板」這件事就是在這一刻被省掉的。
            if (liveBoard != null) {
                payloads.Add(new TextPayload("Marketboard Price:".Loc()));
                AppendMarketbuddyRow(payloads, hq, liveBoard);
                payloads.Add(new TextPayload("\n"));
            }

            payloads.Add(new UIForegroundPayload(20));
            payloads.Add(new IconPayload(BitmapFontIcon.LevelSync));
            payloads.Add(new TextPayload(" " + "Marketboard info is being obtained..".Loc()));
            payloads.Add(new UIForegroundPayload(0));
        } else {
            var ownWorld = mbData.HomeWorld;
            var ownDc = mbData.Datacenter;
            var minWorld = GetNqHqData(mbData.MinimumPrice.Datacenter.Nq?.World, mbData.MinimumPrice.Datacenter.Hq?.World);
            var minDc = GetNqHqData(mbData.MinimumPrice.Region.Nq?.Datacenter, mbData.MinimumPrice.Region.Hq?.Datacenter);

            var priceHeader = false;
            void PriceHeader() {
                if (priceHeader) return;
                payloads.Add(new TextPayload("Marketboard Price:".Loc()));
                priceHeader = true;
            }

            void PrintNqHq<T>(T? nqPrice, T? hqPrice, string format = "N0", bool withGilIcon = true) where T : unmanaged, INumberBase<T> {
                if (nqPrice != null && (plugin.Configuration.ShowBothNqAndHq || !hq)) {
                    if (!hq)
                        payloads.Add(new UIForegroundPayload(506));
                    payloads.Add(new TextPayload($"{nqPrice.Value.ToString(format, FormatProvider)}{(withGilIcon ? GilIcon : "")}"));
                    if (plugin.Configuration.ShowStackSalePrice && !hq && stackQuantity > 1 && withGilIcon)
                        payloads.Add(new TextPayload($" ({(nqPrice.Value * T.CreateChecked(stackQuantity.Value)).ToString(format, FormatProvider)}{GilIcon})"));
                    if (!hq)
                        payloads.Add(new UIForegroundPayload(0));
                }
                if (hqPrice != null && (plugin.Configuration.ShowBothNqAndHq || hq)) {
                    if (nqPrice != null && plugin.Configuration.ShowBothNqAndHq)
                        payloads.Add(new TextPayload("/"));

                    if (hq)
                        payloads.Add(new UIForegroundPayload(506));
                    payloads.Add(new TextPayload($"{HQIcon}{hqPrice.Value.ToString(format, FormatProvider)}{(withGilIcon ? GilIcon : "")}"));
                    if (plugin.Configuration.ShowStackSalePrice && hq && stackQuantity > 1 && withGilIcon)
                        payloads.Add(new TextPayload($" ({(hqPrice.Value * T.CreateChecked(stackQuantity.Value)).ToString(format, FormatProvider)}{GilIcon})"));
                    if (hq)
                        payloads.Add(new UIForegroundPayload(0));
                }
            }

            void PrintTime(DateTime? time) {
                if (time == null) return;
                payloads.Add(new UIForegroundPayload(20));
                payloads.Add(new TextPayload($" ({PrintDuration(DateTime.Now.Subtract(time.Value))})"));
                payloads.Add(new UIForegroundPayload(0));
            }

            T? GetNqHqData<T>(T? nqData, T? hqData) {
                if ((hq ? hqData : nqData) is { } result)
                    return result;
                if (plugin.Configuration.ShowBothNqAndHq)
                    return hq ? nqData : hqData;
                return default;
            }

            if (minDc != ownDc && minDc != null && plugin.Configuration.ShowRegion) {
                PriceHeader();

                var minWorldRegion = hq
                    ? mbData.MinimumPrice.Region.Hq?.World ?? mbData.MinimumPrice.Region.Nq?.World
                    : mbData.MinimumPrice.Region.Nq?.World ?? mbData.MinimumPrice.Region.Hq?.World;

                payloads.Add(new TextPayload("\n  Cheapest (".Loc()));
                payloads.Add(new IconPayload(BitmapFontIcon.CrossWorld));
                payloads.Add(new TextPayload($"{minWorldRegion}"));
                if (plugin.Configuration.ShowDatacenterOnCrossWorlds)
                    payloads.Add(new TextPayload($" {minDc}"));
                payloads.Add(new TextPayload("): "));
                PrintNqHq(mbData.MinimumPrice.Region.Nq?.Price, mbData.MinimumPrice.Region.Hq?.Price);

                if (plugin.Configuration.ShowAge) {
                    var recentTime = hq ? mbData.MinimumPrice.Region.Hq?.Time : mbData.MinimumPrice.Region.Nq?.Time;
                    PrintTime(recentTime);
                }
            }

            if (minWorld != ownWorld && minWorld != null && (plugin.Configuration.ShowDatacenter || (plugin.Configuration.ShowRegion && minDc == ownDc))) {
                PriceHeader();

                payloads.Add(new TextPayload("\n  Cheapest (".Loc()));
                payloads.Add(new IconPayload(BitmapFontIcon.CrossWorld));
                payloads.Add(new TextPayload($"{minWorld}): "));
                PrintNqHq(mbData.MinimumPrice.Datacenter.Nq?.Price, mbData.MinimumPrice.Datacenter.Hq?.Price);

                if (plugin.Configuration.ShowAge) {
                    var recentTime = hq ? mbData.MinimumPrice.Datacenter.Hq?.Time : mbData.MinimumPrice.Datacenter.Nq?.Time;
                    PrintTime(recentTime);
                }
            }

            if (GetNqHqData(mbData.MinimumPrice.World.Nq,  mbData.MinimumPrice.World.Hq) != null && (plugin.Configuration.ShowWorld || (plugin.Configuration.ShowDatacenter && minWorld == ownWorld))) {
                PriceHeader();

                payloads.Add(new TextPayload("\n  Home (??)".Loc(ownWorld) + ": "));
                PrintNqHq(mbData.MinimumPrice.World.Nq?.Price, mbData.MinimumPrice.World.Hq?.Price);

                if (plugin.Configuration.ShowAge) {
                    var recentTime = hq ? mbData.MinimumPrice.World.Hq?.Time : mbData.MinimumPrice.World.Nq?.Time;
                    PrintTime(recentTime);
                }
            }

            // 排在本服最低價底下:同一個世界的兩個來源並列,語意差異由列上的標籤說明。
            if (liveBoard != null) {
                PriceHeader();
                AppendMarketbuddyRow(payloads, hq, liveBoard);
            }

            // 只能在自己的世界上架 ⇒ 用本服最低價,且只看滑鼠所指的品質(拿 NQ 價估 HQ 會誤導)。
            if (plugin.Configuration.ShowAfterTaxEstimate) {
                var homeLowest = hq ? mbData.MinimumPrice.World.Hq?.Price : mbData.MinimumPrice.World.Nq?.Price;
                if (homeLowest is > 0) {
                    PriceHeader();
                    AppendAfterTaxRow(payloads, hq, homeLowest.Value, stackQuantity);
                }
            }

            var recentHeader = false;
            void RecentHeader() {
                if (recentHeader) return;
                if (payloads.Count > 0)
                    payloads.Add(new TextPayload("\n"));
                payloads.Add(new TextPayload("Most Recent Purchase:".Loc()));
                recentHeader = true;
            }

            var recentWorld = GetNqHqData(mbData.MostRecentPurchase.Datacenter.Nq?.World, mbData.MostRecentPurchase.Datacenter.Hq?.World);
            var recentDc = GetNqHqData(mbData.MostRecentPurchase.Region.Nq?.Datacenter, mbData.MostRecentPurchase.Region.Hq?.Datacenter);
            if (recentDc != ownDc && recentDc != null && plugin.Configuration.ShowMostRecentPurchaseRegion) {
                RecentHeader();

                var recentWorldRegion = hq
                    ? mbData.MostRecentPurchase.Region.Hq?.World ?? mbData.MostRecentPurchase.Region.Nq?.World
                    : mbData.MostRecentPurchase.Region.Nq?.World ?? mbData.MostRecentPurchase.Region.Hq?.World;

                payloads.Add(new TextPayload("\n  Region (".Loc()));
                payloads.Add(new IconPayload(BitmapFontIcon.CrossWorld));
                payloads.Add(new TextPayload($"{recentWorldRegion} {recentDc}): "));
                PrintNqHq(mbData.MostRecentPurchase.Region.Nq?.Price, mbData.MostRecentPurchase.Region.Hq?.Price);

                if (plugin.Configuration.ShowAge) {
                    var recentTime = hq ? mbData.MostRecentPurchase.Region.Hq?.Time : mbData.MostRecentPurchase.Region.Nq?.Time;
                    PrintTime(recentTime);
                }
            }

            if (recentWorld != ownWorld && recentWorld != null && (plugin.Configuration.ShowMostRecentPurchase || (plugin.Configuration.ShowMostRecentPurchaseRegion && recentDc == ownDc))) {
                RecentHeader();

                payloads.Add(new TextPayload("\n  Datacenter (".Loc()));
                payloads.Add(new IconPayload(BitmapFontIcon.CrossWorld));
                payloads.Add(new TextPayload($"{recentWorld}): "));
                PrintNqHq(mbData.MostRecentPurchase.Datacenter.Nq?.Price, mbData.MostRecentPurchase.Datacenter.Hq?.Price);

                if (plugin.Configuration.ShowAge) {
                    var recentTime = hq ? mbData.MostRecentPurchase.Datacenter.Hq?.Time : mbData.MostRecentPurchase.Datacenter.Nq?.Time;
                    PrintTime(recentTime);
                }
            }

            if (GetNqHqData(mbData.MostRecentPurchase.World.Nq, mbData.MostRecentPurchase.World.Hq) != null && (plugin.Configuration.ShowMostRecentPurchaseWorld || (plugin.Configuration.ShowMostRecentPurchase && recentWorld == ownWorld))) {
                RecentHeader();

                payloads.Add(new TextPayload("\n  Home (??)".Loc(ownWorld) + ": "));
                PrintNqHq(mbData.MostRecentPurchase.World.Nq?.Price, mbData.MostRecentPurchase.World.Hq?.Price);

                if (plugin.Configuration.ShowAge) {
                    var recentTime = hq ? mbData.MostRecentPurchase.World.Hq?.Time : mbData.MostRecentPurchase.World.Nq?.Time;
                    PrintTime(recentTime);
                }
            }

            if (plugin.Configuration.ShowAverageSalePriceIn > 0) {
                var (salePrice, scope) = plugin.Configuration.ShowAverageSalePriceIn switch {
                    1 => (mbData.AverageSalePrice.World, mbData.HomeWorld),
                    2 => (mbData.AverageSalePrice.Datacenter, mbData.Datacenter),
                    3 => (mbData.AverageSalePrice.Region, mbData.Region),
                    _ => (null, null),
                };
                if (salePrice != null && GetNqHqData(salePrice.Nq, salePrice.Hq) != null) {
                    if (payloads.Count > 0)
                        payloads.Add(new TextPayload("\n"));
                    payloads.Add(new TextPayload("Average sale price (??)".Loc(scope) + ": "));
                    PrintNqHq(salePrice.Nq, salePrice.Hq);
                }
            }

            if (plugin.Configuration.ShowDailySaleVelocityIn > 0) {
                var (saleVelocity, scope) = plugin.Configuration.ShowDailySaleVelocityIn switch {
                    1 => (mbData.DailySaleVelocity.World, mbData.HomeWorld),
                    2 => (mbData.DailySaleVelocity.Datacenter, mbData.Datacenter),
                    3 => (mbData.DailySaleVelocity.Region, mbData.Region),
                    _ => (null, null),
                };
                if (saleVelocity != null && GetNqHqData(saleVelocity.Nq, saleVelocity.Hq) != null) {
                    if (payloads.Count > 0)
                        payloads.Add(new TextPayload("\n"));
                    payloads.Add(new TextPayload("Sales per day (??)".Loc(scope) + ": "));
                    PrintNqHq(saleVelocity.Nq, saleVelocity.Hq, format: "N1", withGilIcon: false);
                }
            }

            if (payloads.Count == 0) {
                payloads.Add(new UIForegroundPayload(20));
                payloads.Add(new TextPayload("No marketboard info is known for this item.\nTry opening the ingame marketboard.".Loc()));
                payloads.Add(new UIForegroundPayload(0));
            }

            // The old data stays visible (original timestamps included) with a status line below
            // while a forced refresh runs, or after one just failed.
            if (lookupState == LookupState.Refreshing) {
                payloads.Add(new UIForegroundPayload(20));
                payloads.Add(new TextPayload("\n"));
                payloads.Add(new IconPayload(BitmapFontIcon.LevelSync));
                payloads.Add(new TextPayload(" " + "Refreshing..".Loc()));
                payloads.Add(new UIForegroundPayload(0));
            } else if (lookupState == LookupState.Faulted) {
                payloads.Add(new UIForegroundPayload(20));
                payloads.Add(new TextPayload("\n"));
                payloads.Add(new IconPayload(BitmapFontIcon.Warning));
                payloads.Add(new TextPayload(" " + "Refresh failed. Universalis is likely experiencing issues.".Loc()));
                payloads.Add(new UIForegroundPayload(0));
            }
        }

        return payloads;
    }

    public void Refresh(IDictionary<uint, MarketBoardData> mbData) {
        if (!ItemPriceLookup.IsPricedRange(Service.GameGui.HoveredItem)) return;
        var (itemId, conversion) = ResolveHovered(Service.GameGui.HoveredItem);
        if (mbData.TryGetValue((uint)(itemId % 500000), out var data)) {
            var newText = ParseMbData(itemId, itemId >= 500000, data, LookupState.Marketable, conversion);
            ScheduleTooltipUpdate(newText);
        }
    }

    public void FetchFailed(ICollection<uint> items) {
        if (!ItemPriceLookup.IsPricedRange(Service.GameGui.HoveredItem)) return;
        var (hoveredItem, conversion) = ResolveHovered(Service.GameGui.HoveredItem);
        if (!items.Contains((uint)(hoveredItem % 500000))) return;
        // Keep showing the retained cache entry (if any) with a failure hint instead of wiping it.
        var cached = plugin.ItemPriceLookup.GetCached(hoveredItem);
        var newText = ParseMbData(hoveredItem, hoveredItem >= 500000, cached, LookupState.Faulted, conversion);
        ScheduleTooltipUpdate(newText);
    }

    // Called from the lookup's thread-pool continuation. While the framework unloads, RunOnFrameworkThread
    // runs the action right here on the pool, so the action itself refuses to touch UI off the framework thread.
    private void ScheduleTooltipUpdate(List<Payload> newText) {
        if (disposed || Service.Framework.IsFrameworkUnloading)
            return;
        Service.Framework.RunOnFrameworkThread(() => {
            if (disposed || !Service.Framework.IsInFrameworkUpdateThread)
                return;
            try {
                var tooltip = Service.GameGui.GetAddonByName("ItemDetail");
                unsafe {
                    if (tooltip.IsNull || !tooltip.IsVisible)
                        return;
                    RestoreToNormal((AtkUnitBase*)tooltip.Address);
                    UpdateItemTooltip((AtkUnitBase*)tooltip.Address, newText);
                }
            } catch (Exception e) {
                Service.PluginLog.Error(e, "Failed to update tooltip");
            }
        });
    }

    private void Cleanup() {
        unsafe {
            var atkUnitBase = (AtkUnitBase*)Service.GameGui.GetAddonByName("ItemDetail").Address;
            if (atkUnitBase == null)
                return;
            // 🔴 NodeListCount 非 0 不保證 NodeList 已配置（同檔另外兩個迴圈也都判了）。
            // 上界之外還要判指標，否則解參考的是野位址 —— AVE 攔不到。
            if (atkUnitBase->UldManager.NodeList == null)
                return;

            for (var n = 0; n < atkUnitBase->UldManager.NodeListCount; n++) {
                var node = atkUnitBase->UldManager.NodeList[n];
                if (node == null)
                    continue;
                if (node->NodeId != NodeId)
                    continue;
                if (node->ParentNode != null && node->ParentNode->ChildNode == node)
                    node->ParentNode->ChildNode = node->PrevSiblingNode;
                if (node->PrevSiblingNode != null)
                    node->PrevSiblingNode->NextSiblingNode = node->NextSiblingNode;
                if (node->NextSiblingNode != null)
                    node->NextSiblingNode->PrevSiblingNode = node->PrevSiblingNode;
                atkUnitBase->UldManager.UpdateDrawNodeList();
                node->Destroy(true);
                break;
            }
        }
    }

    /// <summary>
    /// 問 Marketbuddy 這件道具在本世界最近看到的真實掛單。關掉設定、非道具、沒裝
    /// Marketbuddy、或它沒看過這件道具,一律回 <c>null</c>。
    /// </summary>
    private MarketbuddyListings? QueryMarketbuddy(ulong fullItemId) {
        if (!plugin.Configuration.ShowMarketbuddyListings)
            return null;
        // 與 ItemPriceLookup.ToMarketableItemId 相同的界線:2000000 以上不是道具。
        if (fullItemId >= 2000000)
            return null;
        return plugin.MarketbuddyBridge.Query((uint)(fullItemId % 500000));
    }

    /// <summary>
    /// 印出「Marketbuddy 在市場佈告板上實際看到的掛單」那一列。
    /// </summary>
    /// <remarks>
    /// 🔴 這一列的資料來源與其餘各列<b>完全不同</b>:上面幾列是 Universalis(跨資料中心、
    /// 群眾上傳、可能好幾天前),這一列是本世界、被動收集、真的在板子上看到過的掛單。
    /// ⇒ 列上必須同時寫出<b>世界名</b>與 <b>Marketbuddy</b>,不能只是多一個價格。
    /// <para>
    /// 🔴 <b>年紀永遠印出來</b>,不跟著「顯示資料更新時間」那個設定走:這份資料最舊可以到
    /// 1 小時前,沒有年紀的話使用者沒辦法判斷該不該相信它——那比不顯示更糟。
    /// </para>
    /// <para>
    /// ⚠️ 刻意<b>不印筆數</b>:提供端拿到的是第一頁,「共 N 件」會是錯的。
    /// </para>
    /// </remarks>
    private void AppendMarketbuddyRow(List<Payload> payloads, bool hq, MarketbuddyListings snapshot) {
        // 查不到世界名時印 ? 而不是留白:「不知道」本身要看得見。
        var worldName = UniversalisClientV2.WorldLookup.TryGetValue(snapshot.WorldId, out var world)
            ? world.Name
            : "?";
        // 翻譯鍵含開頭的換行,不拆開;換行包進顏色區段跟上方轉換提示同做法。
        payloads.Add(new UIForegroundPayload(MarketbuddyColor));
        payloads.Add(new TextPayload("\n  Board (??, Marketbuddy)".Loc(worldName)));
        payloads.Add(new UIForegroundPayload(0));
        payloads.Add(new TextPayload(": "));

        if (snapshot.ConfirmedEmpty) {
            // Marketbuddy 走完流程確認過沒人在賣——這是 Universalis 推不出來的資訊。
            payloads.Add(new UIForegroundPayload(20));
            payloads.Add(new TextPayload("nobody is selling this".Loc()));
            payloads.Add(new UIForegroundPayload(0));
        } else {
            // 🔴 0 代表「這個品質沒有掛單」,不是免費。
            var nqPrice = snapshot.LowestPriceNq == 0 ? (uint?)null : snapshot.LowestPriceNq;
            var hqPrice = snapshot.LowestPriceHq == 0 ? (uint?)null : snapshot.LowestPriceHq;
            var showNq = nqPrice != null && (plugin.Configuration.ShowBothNqAndHq || !hq);
            var showHq = hqPrice != null && (plugin.Configuration.ShowBothNqAndHq || hq);

            if (!showNq && !showHq) {
                // 有資料,但看到的全是另一種品質。留白會被讀成「沒查到」,所以明講。
                payloads.Add(new UIForegroundPayload(20));
                payloads.Add(new TextPayload("no listing of this quality".Loc()));
                payloads.Add(new UIForegroundPayload(0));
            } else {
                if (showNq) {
                    if (!hq)
                        payloads.Add(new UIForegroundPayload(MarketbuddyColor));
                    payloads.Add(new TextPayload($"{nqPrice!.Value.ToString("N0", FormatProvider)}{GilIcon}"));
                    if (!hq)
                        payloads.Add(new UIForegroundPayload(0));
                }

                if (showHq) {
                    if (showNq)
                        payloads.Add(new TextPayload("/"));
                    if (hq)
                        payloads.Add(new UIForegroundPayload(MarketbuddyColor));
                    payloads.Add(new TextPayload($"{HQIcon}{hqPrice!.Value.ToString("N0", FormatProvider)}{GilIcon}"));
                    if (hq)
                        payloads.Add(new UIForegroundPayload(0));
                }
            }
        }

        var observed = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.ObservedAtUnixMs).LocalDateTime;
        payloads.Add(new UIForegroundPayload(20));
        payloads.Add(new TextPayload($" ({PrintDuration(DateTime.Now - observed)})"));
        payloads.Add(new UIForegroundPayload(0));
    }

    /// <summary>「本服最低價 → 扣稅後約拿多少」。整組數字照「顯示整組出售價格」的開關另外附上。</summary>
    private void AppendAfterTaxRow(List<Payload> payloads, bool hq, long unitPrice, int? stackQuantity) {
        var (percent, _) = plugin.SaleTax.Current(DateTime.UtcNow);
        var price = $"{(hq ? HQIcon.ToString() : "")}{unitPrice.ToString("N0", FormatProvider)}{GilIcon}";
        var net = $"{SaleTax.NetProceeds(unitPrice, percent).ToString("N0", FormatProvider)}{GilIcon}";
        if (plugin.Configuration.ShowStackSalePrice && stackQuantity > 1)
            net += $" ({SaleTax.NetProceeds(unitPrice * stackQuantity.Value, percent).ToString("N0", FormatProvider)}{GilIcon})";
        payloads.Add(new TextPayload("\n  Home lowest ?? → after tax about ?? (??% tax)".Loc(price, net, percent)));
    }

    private static string PrintDuration(TimeSpan span) {
        if (span.Days > 0)
            return "??d ago".Loc(span.Days);
        if (span.Hours > 0)
            return "??h ago".Loc(span.Hours);
        if (span.Minutes > 0)
            return "??m ago".Loc(span.Minutes);
        return "just now".Loc();
    }

    // No finalizer on purpose: Cleanup walks and edits the ItemDetail node tree, which is only
    // safe on the framework thread, never on the finalizer thread.
    public void Dispose() {
        disposed = true;
        Cleanup();
    }
}
