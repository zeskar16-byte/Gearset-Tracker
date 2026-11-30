using System;
using System.Collections.Generic;
using System.Numerics;
using System.IO;
using System.Text;
using System.Linq;
using Dalamud.Game.Command;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GearsetInspector;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private readonly IDalamudPluginInterface pi;
    private readonly IGameGui gui;
    private readonly IClientState client;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private string[]? matches;
    private ulong snapshotId;
    private bool failed;
    private readonly ICommandManager commands;
    private readonly IDataManager data;
    private bool settingsOpen, exportRequested;
    private bool tooltips = true;
    private string exportStatus = "";

    public Plugin(IDalamudPluginInterface pi, IGameGui gui, IClientState client,
        IFramework framework, IPluginLog log, ICommandManager commands, IDataManager data)
    {
        this.pi = pi;
        this.gui = gui;
        this.client = client;
        this.framework = framework;
        this.log = log;
        this.commands = commands;
        this.data = data;
        commands.AddHandler("/gsi", new CommandInfo((_, _) => settingsOpen = true) { HelpMessage = "Open Gearset Inspector settings and CSV export." });
        pi.UiBuilder.OpenConfigUi += OpenSettings;
        framework.Update += Update;
        pi.UiBuilder.Draw += Draw;
    }

    private bool Visible(string name)
    {
        var addon = gui.GetAddonByName<AtkUnitBase>(name);
        return addon != null && addon->IsVisible;
    }

    private void Update(IFramework _)
    {
        if (exportRequested) { exportRequested = false; ExportCsv(); }
        matches = null;
        if (!tooltips || failed || !client.IsLoggedIn || gui.GameUiHidden ||
            !Visible("ArmouryBoard") || !Visible("ItemDetail")) return;
        var id = gui.HoveredItem;
        if (id == 0 || id > uint.MaxValue) return;
        try
        {
            var module = RaptureGearsetModule.Instance();
            if (module == null) return;
            var result = new List<string>();
            for (var i = 0; i < 100; i++)
            {
                if (!module->IsValidGearset(i)) continue;
                var set = module->GetGearset(i);
                if (set == null || (set->Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0) continue;
                foreach (var item in set->Items)
                {
                    if (item.ItemId != id) continue;
                    result.Add($"#{i + 1:D2} — {set->NameString}");
                    break;
                }
            }
            snapshotId = id;
            matches = result.ToArray();
        }
        catch (Exception ex)
        {
            failed = true;
            log.Error(ex, "Gearset Inspector disabled its lookup after an error.");
        }
    }

    private void Draw()
    {
        DrawSettings();
        var rows = matches;
        if (rows == null || snapshotId != gui.HoveredItem || gui.GameUiHidden) return;
        var tip = gui.GetAddonByName<AtkUnitBase>("ItemDetail");
        if (tip == null || !tip->IsVisible || tip->RootNode == null) return;
        var viewport = ImGui.GetMainViewport();
        var left = viewport.Pos.X;
        var top = viewport.Pos.Y;
        var right = left + viewport.Size.X;
        var bottom = top + viewport.Size.Y;
        var x = left + tip->X;
        var y = top + tip->Y;
        var tipWidth = tip->RootNode->Width * tip->Scale;
        var width = Math.Min(360f, viewport.Size.X);
        var height = Math.Min(80f + Math.Max(1, rows.Length) * ImGui.GetTextLineHeightWithSpacing(), viewport.Size.Y * 0.75f);
        var px = x + tipWidth + 6;
        if (px + width > right) px = x - width - 6;
        px = Math.Clamp(px, left, Math.Max(left, right - width));
        y = Math.Clamp(y, top, Math.Max(top, bottom - height));
        ImGui.SetNextWindowPos(new Vector2(px, y));
        ImGui.SetNextWindowSize(new Vector2(width, height));
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings |
                    ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav |
                    ImGuiWindowFlags.NoInputs;
        if (ImGui.Begin("Gearset Inspector##Hover", flags))
        {
            ImGui.TextColored(new Vector4(0.90f, 0.80f, 0.55f, 1), $"Gearset references ({rows.Length})");
            ImGui.Separator();
            if (rows.Length == 0) ImGui.TextUnformatted("No matching saved gearset item ID.");
            foreach (var row in rows) ImGui.TextUnformatted(row);
            ImGui.TextDisabled("Item ID match; duplicate copies may differ.");
        }
        ImGui.End();
    }

    private void OpenSettings() => settingsOpen = true;

    private void DrawSettings()
    {
        if (!settingsOpen) return;
        ImGui.SetNextWindowSize(new Vector2(540, 220), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Gearset Inspector Settings", ref settingsOpen))
        {
            ImGui.Checkbox("Enable gearset tooltips", ref tooltips);
            ImGui.TextWrapped("Export linked Armoury Chest and equipped gear, plus Stats. Duplicate item IDs may share matches. Stats include nominal materia bonuses (before caps).");
            if (ImGui.Button("Export Armoury Chest CSV")) exportRequested = true;
            ImGui.TextWrapped(exportStatus);
        }
        ImGui.End();
    }

    private void ExportCsv()
    {
        try
        {
            if (!client.IsLoggedIn) throw new InvalidOperationException("Log in before exporting.");
            var inventory = InventoryManager.Instance();
            var module = RaptureGearsetModule.Instance();
            if (inventory == null || module == null) throw new InvalidOperationException("Inventory unavailable.");
            var sets = new List<(string Name, HashSet<uint> Ids)>();
            for (int i = 0; i < 100; i++)
            {
                if (!module->IsValidGearset(i)) continue;
                var set = module->GetGearset(i);
                if (set == null || (set->Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0) continue;
                var ids = new HashSet<uint>();
                foreach (var item in set->Items) ids.Add(item.ItemId);
                sets.Add(($"#{i + 1:D2} — {set->NameString}", ids));
            }
            var categories = new (string Name, InventoryType Type)[] {
                ("Weapon (Primary)", InventoryType.ArmoryMainHand),
                ("Weapon (Secondary)", InventoryType.ArmoryOffHand),
                ("Hat", InventoryType.ArmoryHead), ("Body", InventoryType.ArmoryBody),
                ("Gloves", InventoryType.ArmoryHands), ("Pants", InventoryType.ArmoryLegs),
                ("Boots", InventoryType.ArmoryFeets), ("Earrings", InventoryType.ArmoryEar),
                ("Necklace", InventoryType.ArmoryNeck), ("Wrist", InventoryType.ArmoryWrist),
                ("Rings", InventoryType.ArmoryRings)
            };
            var sheet = data.GetExcelSheet<Item>();
            var csv = new StringBuilder();
            void Row(IEnumerable<string> cells) => csv.AppendLine(string.Join(",", cells.Select(CsvCell)));
            var header = new[] {"Category", "Item name", "Armoury slot", "Item ID", "HQ", "Item level", "Total references"}.Concat(sets.Select(s => s.Name)).ToArray();
            var stats = new List<string[]>();
            var equipped = inventory->GetInventoryContainer(InventoryType.EquippedItems);
            if (equipped == null || !equipped->IsLoaded) throw new InvalidOperationException("Equipped inventory unavailable.");
            int[][] equippedSlots = { new[]{0}, new[]{1}, new[]{2}, new[]{3}, new[]{4}, new[]{6}, new[]{7}, new[]{8}, new[]{9}, new[]{10}, new[]{11,12} };
            int categoryIndex = -1;
            foreach (var category in categories)
            {
                categoryIndex++;
                Row(new[] { "=== " + category.Name + " ===" }.Concat(Enumerable.Repeat("", header.Length - 1)));
                Row(header);
                var container = inventory->GetInventoryContainer(category.Type);
                if (container == null || !container->IsLoaded) throw new InvalidOperationException("Armoury Chest data unavailable: " + category.Name);
                foreach (var location in Enumerable.Range(0, container->Size).Select(i => (Slot:i, Equipped:false)).Concat(equippedSlots[categoryIndex].Select(i => (Slot:i, Equipped:true))))
                {
                    int i = location.Slot;
                    var item = location.Equipped ? equipped->GetInventorySlot(i) : container->GetInventorySlot(i);
                    if (item == null || item->ItemId == 0) continue;
                    uint id = item->ItemId;
                    bool hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                    uint key = id + (hq ? 1000000u : 0u);
                    var row = sheet.GetRow(id);
                    var marks = sets.Select(s => s.Ids.Contains(key) ? "1" : "0").ToArray();
                    if (!marks.Contains("1")) continue;
                    var values = new int[6];
                    uint[] statIds = {27, 44, 22, 45, 46, 19};
                    for (int j = 0; j < row.BaseParam.Count; j++)
                    {
                        int k = Array.IndexOf(statIds, row.BaseParam[j].RowId);
                        if (k >= 0) values[k] += row.BaseParamValue[j];
                    }
                    if (hq) for (int j = 0; j < row.BaseParamSpecial.Count; j++)
                    {
                        int k = Array.IndexOf(statIds, row.BaseParamSpecial[j].RowId);
                        if (k >= 0) values[k] += row.BaseParamValueSpecial[j];
                    }
                    var materiaSheet = data.GetExcelSheet<Materia>();
                    for (int j = 0; j < 5; j++)
                    {
                        if (item->Materia[j] == 0) continue;
                        var materia = materiaSheet.GetRow(item->Materia[j]);
                        int k = Array.IndexOf(statIds, materia.BaseParam.RowId);
                        int grade = item->MateriaGrades[j];
                        if (k >= 0 && grade < materia.Value.Count) values[k] += materia.Value[grade];
                    }
                    stats.Add(new[]{row.Name.ToString(), category.Name}.Concat(values.Select(v => v.ToString())).ToArray());
                    Row(new[] {category.Name, row.Name.ToString(), (location.Equipped ? "Equipped " : "Armoury ") + (i+1).ToString(), id.ToString(), hq ? "Yes" : "No", row.LevelItem.RowId.ToString(), marks.Count(m => m == "1").ToString()}.Concat(marks));
                }
                Row(Enumerable.Repeat("", header.Length));
            }
            Row(new[]{"=== Stats ==="});
            Row(new[]{"Item name", "Category", "Critical Hit Rate", "Determination", "Direct Hit", "Skill Speed", "Spell Speed", "Tenacity"});
            foreach (var stat in stats) Row(stat);
            Row(new[]{"Note: materia bonuses are nominal, before item stat caps; duplicate item IDs may share matches."});
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GearsetInspector");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"Armoury-{DateTime.Now:yyyyMMdd-HHmmss-fff}.csv");
            File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
            exportStatus = "Export saved: " + path;
        }
        catch (Exception ex) { exportStatus = "Export failed: " + ex.Message; log.Error(ex, "CSV export failed"); }
    }

    private static string CsvCell(string value)
    {
        if (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public void Dispose()
    {
        commands.RemoveHandler("/gsi");
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        matches = null;
    }
}