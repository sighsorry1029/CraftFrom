using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CraftFrom;

// The UI only reads the shared preview. It neither acquires network ownership
// nor invokes a station interaction, inventory mutation or payment operation.
[HarmonyPatch]
internal sealed class StationHoverUi : MonoBehaviour
{
    private const int Columns = 5;
    private const int MaximumRows = 4;
    private const float CellWidth = 82f;
    private const float CellHeight = 96f;
    private const float Spacing = 5f;
    private const float GroupGap = 12f;
    private static readonly Color32 NextItemColor = new(255, 215, 90, 255);
    private static readonly string OrderHintStyle = "<size=70%><color=#" + ColorUtility.ToHtmlStringRGB(NextItemColor) + ">";
    private static string orderHintLine, orderHintWithChest;
    private static int orderHintRevision = -1;
    private static StationHoverUi instance;
    private static float nextCreationAttempt;
    private static bool loggedFailure;
    private readonly List<Element> inputs = new();
    private readonly List<Element> occupiedSlots = new();
    private Hud hud;
    private TMP_Text hoverText;
    private GameObject root;
    private GameObject elementTemplate;
    private int lastFrame = -1;
    private RectTransform inputGrid;
    private RectTransform progressGrid;
    private int inputCount;
    private int progressCount;
    private StationHoverPreview displayedPreview;
    private IReadOnlyList<CookingProgress> displayedProgress;
    private string displayedLanguage;
    private int displayedRows = -1;
    private float displayedScale;

    internal static GameObject Root => instance ? instance.root : null;
    internal static bool Visible => Root && Root.activeInHierarchy;
    internal static int VisibleInputCount => Visible ? instance.inputCount : 0;
    internal static int VisibleProgressCount => Visible ? instance.progressCount : 0;
    internal static int VisibleCount => VisibleInputCount + VisibleProgressCount;

    [HarmonyPatch(typeof(Hud), "Awake"), HarmonyPostfix]
    private static void HudReady(Hud __instance)
    {
        if (Enabled()) EnsureCreated(__instance);
    }

    [HarmonyPatch(typeof(Hud), "UpdateCrosshair"), HarmonyPostfix, HarmonyAfter(StationHoverRouting.FineDiningId)]
    private static void CrosshairUpdated(Hud __instance, Player player) => Refresh(__instance, player);

    // Text instructions are independent of icon ownership and row preferences.
    // FineDining can render its own icons while this native tooltip describes
    // CraftFrom's configured one-click fill action exactly once.
    [HarmonyPatch(typeof(CookingStation), nameof(CookingStation.GetHoverText)), HarmonyPostfix]
    private static void CookingHint(CookingStation __instance, ref string __result) =>
        __result = StationFillHint.Append(__instance, false, __result);

    [HarmonyPatch(typeof(Fireplace), nameof(Fireplace.GetHoverText)), HarmonyPostfix]
    private static void FireplaceHint(Fireplace __instance, ref string __result) =>
        __result = StationFillHint.Append(__instance, true, __result);

    [HarmonyPatch(typeof(Fermenter), nameof(Fermenter.GetHoverText)), HarmonyPostfix]
    private static void FermenterHint(Fermenter __instance, ref string __result) =>
        __result = StationFillHint.Append(__instance, false, StationHoverTime.Append(__instance, false, __result));

    [HarmonyPatch(typeof(Turret), nameof(Turret.GetHoverText)), HarmonyPostfix]
    private static void TurretHint(Turret __instance, ref string __result) =>
        __result = StationFillHint.Append(__instance, false, __result);

    [HarmonyPatch(typeof(Switch), nameof(Switch.GetHoverText)), HarmonyPostfix]
    private static void SwitchHint(Switch __instance, ref string __result)
    {
        if (TryResolve(__instance.gameObject, out var station, out bool fuel))
            __result = StationFillHint.Append(station, fuel, StationHoverTime.Append(station, fuel, __result));
    }

    [HarmonyPatch(typeof(Hud), "OnDestroy"), HarmonyPrefix]
    private static void HudDestroyed(Hud __instance)
    {
        if (instance && instance.hud == __instance) Reset();
    }

    private static bool Enabled() => Plugin.PatchesReady && Plugin.HoverPatchesReady &&
        Plugin.ShowStationIconsAndTimers?.Value == true &&
        Plugin.HoverRows != null && Plugin.HoverRows.Value > 0;

    private static bool CanShow(Hud currentHud, Player player) => currentHud && player &&
        player == Player.m_localPlayer && !player.IsDead() && !player.IsTeleporting() && !player.InCutscene() &&
        currentHud.IsVisible() && currentHud.m_crosshair && currentHud.m_crosshair.gameObject.activeInHierarchy &&
        !Menu.IsVisible() && !InventoryGui.IsVisible() && !global::Console.IsVisible() &&
        !StoreGui.IsVisible() && !TextInput.IsVisible() && !Minimap.IsOpen() &&
        (!TextViewer.instance || !TextViewer.instance.IsVisible()) && (!Chat.instance || !Chat.instance.HasFocus());

    internal static void Refresh(Hud currentHud, Player player)
    {
        try
        {
            bool standalone = Enabled();
            bool orderHint = Plugin.ShowInputOrderHint?.Value == true;
            if ((!standalone && !orderHint) || !CanShow(currentHud, player) ||
                !TryResolve(player.GetHoverObject(), out var station, out bool fuel))
            {
                Hide();
                return;
            }
            if (orderHint && ProductionPlanner.Supports(station, fuel) && ProductionExecution.Available(station))
                AppendInputOrder(currentHud.m_hoverName, station, fuel);
            if (!standalone || !StationHoverRouting.AllowStandalone(station, fuel))
            {
                Hide();
                return;
            }
            var preview = API.GetStationHoverPreview(station, fuel, API.IsStationFillAllRequested());
            var progress = station is CookingStation cooking && preview.Status != "unsupported" && preview.Status != "unavailable"
                ? StationHoverTime.CookingSlots(cooking) : null;
            Show(currentHud, preview, progress);
        }
        catch (Exception error) { Failed(error); }
    }

    private static void AppendInputOrder(TMP_Text hover, Component station, bool fuel)
    {
        if (!hover || string.IsNullOrEmpty(hover.text)) return;
        int revision = ModText.Revision;
        if (orderHintRevision != revision)
        {
            string inventory = OrderHintStyle + ModText.Get("input_order");
            orderHintLine = inventory + "</color></size>";
            orderHintWithChest = inventory + "\n" + ModText.Get("chest_input_order") + "</color></size>";
            orderHintRevision = revision;
        }
        // Check the input's supported types, not current stock. The hint also
        // explains how to set the preference before a chest has been filled.
        bool chestOrder = ChestCatalog.Range > 0f && (station switch
        {
            Smelter smelter => !fuel && smelter.m_conversion?.Count > 1,
            CookingStation cooking => !fuel && cooking.m_conversion?.Count > 1,
            Fermenter fermenter => !fuel && fermenter.m_conversion?.Count > 1,
            ShieldGenerator shield => fuel && shield.m_fuelItems?.Count > 1,
            _ => false
        });
        string line = chestOrder ? orderHintWithChest : orderHintLine;
        string text = hover.text;
        if (!text.EndsWith(line, StringComparison.Ordinal))
            hover.text = text.EndsWith("\n", StringComparison.Ordinal) ? text + line : text + "\n" + line;
    }

    internal static bool TryResolve(GameObject hovered, out Component station, out bool fuel)
    {
        station = null;
        fuel = false;
        if (!hovered) return false;
        var hoverable = hovered.GetComponentInParent<Hoverable>();
        if (hoverable is Fireplace fireplace)
        {
            station = fireplace;
            fuel = true;
            return true;
        }
        if (hoverable is CookingStation cooking && !cooking.m_addFoodSwitch)
        {
            station = cooking;
            return true;
        }
        if (hoverable is Fermenter fermenter) { station = fermenter; return true; }
        if (hoverable is Turret turret) { station = turret; return true; }
        return hoverable is Switch selected && ProductionInput.TryResolve(selected, out station, out fuel);
    }

    internal static bool Show(Hud currentHud, StationHoverPreview preview, IReadOnlyList<CookingProgress> progress = null)
    {
        try
        {
            if (!Enabled() || preview == null || preview.Status == "unsupported" || preview.Status == "unavailable")
            {
                Hide();
                return false;
            }
            if (preview.Available.Count != preview.Items.Count || preview.Planned.Count != preview.Items.Count ||
                preview.Backpack.Count != preview.Items.Count) throw new InvalidOperationException("Invalid hover preview lengths.");
            int rows = Math.Max(0, Math.Min(MaximumRows, Plugin.HoverRows.Value));
            int slots = Math.Min(progress?.Count ?? 0, rows * Columns);
            int slotRows = RowCount(slots);
            int count = preview.Status == "ready" ? Math.Min(preview.Items.Count, (rows - slotRows) * Columns) : 0;
            if (slots + count == 0 || !EnsureCreated(currentHud))
            {
                Hide();
                return false;
            }
            instance.EnsureElements(instance.occupiedSlots, instance.progressGrid, slots, true);
            instance.EnsureElements(instance.inputs, instance.inputGrid, count, false);
            string language = Localization.instance?.GetSelectedLanguage() ?? "";
            float scale = Plugin.HoverScale.Value;
            if (float.IsNaN(scale) || float.IsInfinity(scale)) scale = 1f;
            scale = Mathf.Clamp(scale, 0.5f, 2f);
            bool languageChanged = instance.displayedLanguage != language;
            bool rowsChanged = instance.displayedRows != rows;
            bool collect = preview.Status == "collect";
            if (!ReferenceEquals(instance.displayedProgress, progress) || languageChanged || rowsChanged ||
                collect != (instance.displayedPreview?.Status == "collect"))
            {
                for (int i = 0; i < slots; ++i)
                    instance.occupiedSlots[i].SetProgress(progress[i], language, collect && progress[i].CollectNext);
                for (int i = slots; i < instance.progressCount; ++i) instance.occupiedSlots[i].Hide();
                instance.displayedProgress = progress;
            }
            if (!ReferenceEquals(instance.displayedPreview, preview) || languageChanged || rowsChanged || instance.inputCount != count)
            {
                for (int i = 0; i < count; ++i)
                    instance.inputs[i].SetInput(preview.Items[i], preview.Available[i], language, i == preview.NextIndex);
                for (int i = count; i < instance.inputCount; ++i) instance.inputs[i].Hide();
                instance.displayedPreview = preview;
            }
            if (instance.inputCount != count || instance.progressCount != slots || instance.displayedScale != scale)
            {
                int inputRows = RowCount(count);
                float offset = slots > 0 && count > 0 ? GridHeight(slotRows) + GroupGap : 0f;
                instance.inputGrid.anchoredPosition = Vector2.down * offset;
                instance.inputGrid.gameObject.SetActive(count > 0);
                instance.progressGrid.gameObject.SetActive(slots > 0);
                var rect = (RectTransform)instance.root.transform;
                rect.localScale = Vector3.one * scale;
                rect.sizeDelta = new Vector2(Columns * CellWidth + (Columns - 1) * Spacing,
                    count > 0 ? offset + GridHeight(inputRows) : GridHeight(slotRows));
                instance.displayedScale = scale;
            }
            instance.displayedLanguage = language;
            instance.displayedRows = rows;
            instance.inputCount = count;
            instance.progressCount = slots;
            instance.lastFrame = Time.frameCount;
            if (!instance.root.activeSelf) instance.root.SetActive(true);
            instance.Layout();
            return true;
        }
        catch (Exception error)
        {
            Failed(error);
            return false;
        }
    }

    private static int RowCount(int count) => (count + Columns - 1) / Columns;
    private static float GridHeight(int rows) => rows * CellHeight + Math.Max(0, rows - 1) * Spacing;

    private static bool EnsureCreated(Hud currentHud)
    {
        if (!currentHud || !currentHud.m_hoverName) return false;
        if (instance && instance.hud == currentHud && instance.root) return true;
        if (Time.unscaledTime < nextCreationAttempt) return false;
        var template = InventoryGui.instance?.m_playerGrid?.m_elementPrefab;
        if (!template) return false;
        ReleaseCurrent();
        StationHoverUi candidate = null;
        try
        {
            candidate = currentHud.gameObject.AddComponent<StationHoverUi>();
            candidate.Create(currentHud, template);
            instance = candidate;
            return true;
        }
        catch (Exception error)
        {
            if (candidate)
            {
                candidate.DestroyRoot();
                Object.Destroy(candidate);
            }
            nextCreationAttempt = Time.unscaledTime + 1f;
            Failed(error);
            return false;
        }
    }

    private void Create(Hud currentHud, GameObject template)
    {
        hud = currentHud;
        hoverText = currentHud.m_hoverName;
        elementTemplate = template;
        root = new GameObject("CraftFrom_StationHints", typeof(RectTransform));
        root.SetActive(false);
        root.transform.SetParent(hoverText.rectTransform.parent, false);
        var rect = (RectTransform)root.transform;
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.pivot = new Vector2(0f, 1f);
        progressGrid = CreateGrid("CraftFrom_CookingProgress", rect);
        inputGrid = CreateGrid("CraftFrom_Inputs", rect);
    }

    private void EnsureElements(List<Element> pool, Transform parent, int count, bool progress)
    {
        if (pool.Count >= count) return;
        try
        {
            while (pool.Count < count) pool.Add(new Element(elementTemplate, parent, pool.Count, progress));
        }
        catch
        {
            // A template change may fail after cloning. Release the whole owned
            // root so incomplete cells never accumulate on subsequent frames.
            ReleaseCurrent();
            nextCreationAttempt = Time.unscaledTime + 1f;
            throw;
        }
    }

    private static RectTransform CreateGrid(string name, RectTransform parent)
    {
        var holder = new GameObject(name, typeof(RectTransform));
        holder.SetActive(false);
        var rect = (RectTransform)holder.transform;
        rect.SetParent(parent, false);
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0f, 1f);
        rect.anchoredPosition = Vector2.zero;
        rect.sizeDelta = new Vector2(Columns * CellWidth + (Columns - 1) * Spacing, GridHeight(MaximumRows));
        var grid = holder.AddComponent<GridLayoutGroup>();
        grid.startCorner = GridLayoutGroup.Corner.UpperLeft;
        grid.startAxis = GridLayoutGroup.Axis.Horizontal;
        grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
        grid.constraintCount = Columns;
        grid.cellSize = new Vector2(CellWidth, CellHeight);
        grid.spacing = new Vector2(Spacing, Spacing);
        grid.childAlignment = TextAnchor.UpperLeft;
        return rect;
    }

    private void LateUpdate()
    {
        try
        {
            if (lastFrame != Time.frameCount || !Enabled() || !CanShow(hud, Player.m_localPlayer)) Hide();
            else Layout();
        }
        catch (Exception error) { Failed(error); }
    }

    private void Layout()
    {
        if (!root || !hoverText || !root.activeSelf) return;
        if (hoverText.havePropertiesChanged) hoverText.ForceMeshUpdate();
        var hoverRect = hoverText.rectTransform;
        var bottom = hoverText.textInfo.characterCount > 0 ? hoverText.textBounds.min : new Vector3(hoverRect.rect.xMin, hoverRect.rect.yMin);
        if (float.IsNaN(bottom.x) || float.IsInfinity(bottom.x) || float.IsNaN(bottom.y) || float.IsInfinity(bottom.y))
            bottom = new Vector3(hoverRect.rect.xMin, hoverRect.rect.yMin);
        var point = root.transform.parent.InverseTransformPoint(hoverRect.TransformPoint(bottom));
        root.transform.localPosition = new Vector3(point.x, point.y - 6f, 0f);
    }

    internal static void Hide()
    {
        if (!instance) return;
        instance.lastFrame = -1;
        if (instance.root && instance.root.activeSelf) instance.root.SetActive(false);
    }

    internal static void Reset()
    {
        nextCreationAttempt = 0f;
        loggedFailure = false;
        StationFillHint.Reset();
        ReleaseCurrent();
    }

    private static void ReleaseCurrent()
    {
        var previous = instance;
        instance = null;
        if (!previous) return;
        previous.DestroyRoot();
        Object.Destroy(previous);
    }

    private static void Failed(Exception error)
    {
        Hide();
        if (loggedFailure) return;
        loggedFailure = true;
        Plugin.Log?.LogWarning($"Station hover icons could not be displayed: {error.GetBaseException().Message}");
    }

    private void DestroyRoot()
    {
        if (root)
        {
            root.SetActive(false);
            Object.Destroy(root);
        }
        root = null;
        displayedPreview = null;
        displayedProgress = null;
        displayedLanguage = null;
        displayedRows = -1;
        inputs.Clear();
        occupiedSlots.Clear();
        inputGrid = progressGrid = null;
        inputCount = progressCount = 0;
        elementTemplate = null;
        hud = null;
        hoverText = null;
    }

    private void OnDestroy()
    {
        if (ReferenceEquals(instance, this)) instance = null;
        DestroyRoot();
    }

    private sealed class Element
    {
        private readonly GameObject go;
        private readonly Image icon;
        private readonly TMP_Text name;
        private readonly TMP_Text detail;
        private ItemDrop displayedItem;
        private string displayedLanguage;
        private int displayedAmount = -1;

        internal Element(GameObject template, Transform parent, int index, bool progress)
        {
            go = Object.Instantiate(template, parent);
            go.name = (progress ? "CraftFrom_Slot_" : "CraftFrom_StationInput_") + index;
            // TouchRaycastPadding requires the inventory element's Image. Keep
            // the cloned components attached while disabling the background and interaction.
            var background = go.GetComponent<Image>();
            if (background) background.enabled = false;
            foreach (var behaviour in go.GetComponentsInChildren<MonoBehaviour>(true))
                if (!(behaviour is Graphic)) behaviour.enabled = false;
            var iconChild = go.transform.Find("icon");
            var labelChild = go.transform.Find("amount");
            icon = iconChild ? iconChild.GetComponent<Image>() : null;
            name = labelChild ? labelChild.GetComponent<TMP_Text>() : null;
            if (!icon || !name) throw new InvalidOperationException("Inventory icon template is incomplete.");
            iconChild.gameObject.SetActive(true);
            foreach (Transform child in go.transform)
                if (child != iconChild && child != labelChild) child.gameObject.SetActive(false);
            var iconRect = icon.rectTransform;
            iconRect.anchorMin = iconRect.anchorMax = new Vector2(0.5f, 1f);
            iconRect.pivot = new Vector2(0.5f, 1f);
            iconRect.anchoredPosition = Vector2.zero;
            iconRect.sizeDelta = new Vector2(72f, 72f);
            icon.preserveAspect = true;
            detail = CloneText(name, progress ? "CraftFrom_SlotStatus" : "CraftFrom_Available");
            ConfigureText(name, 72f, 24f, 11f, 2);
            ConfigureText(detail, progress ? 0f : 51f, progress ? 34f : 20f, progress ? 14f : 13f, progress ? 2 : 1);
            detail.alignment = progress ? TextAlignmentOptions.Top : TextAlignmentOptions.BottomRight;
            detail.color = progress ? new Color32(255, 200, 96, 255) : Color.white;
            detail.fontStyle |= FontStyles.Bold;
            foreach (var graphic in go.GetComponentsInChildren<Graphic>(true)) graphic.raycastTarget = false;
            Hide();
        }

        private TMP_Text CloneText(TMP_Text template, string label)
        {
            var clone = Object.Instantiate(template.gameObject, go.transform);
            clone.name = label;
            return clone.GetComponent<TMP_Text>();
        }

        private static void ConfigureText(TMP_Text text, float top, float height, float size, int lines)
        {
            text.gameObject.SetActive(true);
            text.enabled = true;
            var rect = text.rectTransform;
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.anchoredPosition = new Vector2(0f, -top);
            rect.sizeDelta = new Vector2(-4f, height);
            text.fontSize = size;
            text.enableAutoSizing = true;
            text.fontSizeMin = 8f;
            text.fontSizeMax = size;
            text.maxVisibleLines = lines;
            text.textWrappingMode = lines > 1 ? TextWrappingModes.Normal : TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.alignment = TextAlignmentOptions.Center;
            text.color = Color.white;
        }

        internal void SetInput(ItemDrop input, int available, string language, bool isNext)
        {
            if (!ShowItem(input, language)) return;
            name.color = isNext ? NextItemColor : Color.white;
            if (available == displayedAmount) return;
            detail.text = "×" + available.ToString("N0", CultureInfo.InvariantCulture);
            displayedAmount = available;
        }

        internal void SetProgress(CookingProgress slot, string language, bool collectNext)
        {
            if (!ShowItem(slot.Item, language)) return;
            name.color = collectNext ? NextItemColor : Color.white;
            if (detail.text != slot.Text) detail.text = slot.Text;
        }

        private bool ShowItem(ItemDrop item, string language)
        {
            if (!item || item.m_itemData?.m_shared == null) { Hide(); return false; }
            if (!go.activeSelf) go.SetActive(true);
            if (displayedItem == item && displayedLanguage == language) return true;
            var data = item.m_itemData.m_shared;
            var icons = data.m_icons;
            icon.sprite = icons != null && icons.Length > 0 ? icons[0] : null;
            icon.enabled = icon.sprite;
            name.text = Localization.instance != null ? Localization.instance.Localize(data.m_name) : data.m_name;
            displayedItem = item;
            displayedLanguage = language;
            return true;
        }

        internal void Hide() => go.SetActive(false);
    }
}
