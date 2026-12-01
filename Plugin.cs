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
    private bool settingsOpen, exportRequested, scanRequested;
    private readonly List<string> consolidation = new();
    private readonly List<(uint Old,uint Keep,string Text)> swaps = new();
    private (uint Old,uint Keep,string Text)? pending, requested;
    private readonly Dictionary<uint,uint> highest = new();
    private readonly Dictionary<uint,bool> selectHighest = new();
    private (uint Old,uint Keep,string Text)[]? bulkPreview, bulkRequested;
    private bool showResult;
    private string resultTitle = "";
    private string swapStatus = "";
    private readonly string[] fights = {"UCOB", "UWU", "TEA", "DSR", "TOP", "FRU", "DMU"};
    private readonly int[] sync = {345,375,475,605,635,735,0};
    private bool tooltips = true;
    private bool includeUnowned = true;
    private readonly Dictionary<uint,string> candidateUses = new();
    private bool singleLinkedOpen, singleLinkedRequested;
    private string singleLinkedStatus = "";
    private (string Name, uint Level, string Set, uint Id)[] singleLinkedRows = Array.Empty<(string,uint,string,uint)>();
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
        if (requested is { } change) {
            requested = null;
            resultTitle = ApplySwap(change.Old, change.Keep, change.Text) ? "Replacement complete" : "Replacement failed";
            showResult = true;
        }
        if (bulkRequested is { } batch) {
            bulkRequested = null;
            int succeeded = 0;
            var failures = new List<string>();
            foreach (var bulkChange in batch) {
                if (ApplySwap(bulkChange.Old, bulkChange.Keep, bulkChange.Text)) succeeded++;
                else { failures.Add(ItemName(bulkChange.Old) + ": " + swapStatus); break; }
            }
            int skipped = batch.Length - succeeded - failures.Count;
            swapStatus = $"Completed: {succeeded} | Failed: {failures.Count} | Skipped: {skipped}\n" + string.Join("\n", failures);
            resultTitle = "Bulk replacement results";
            showResult = true;
        }
        if (scanRequested) { scanRequested = false; ScanConsolidation(); }
        if (exportRequested) { exportRequested = false; ExportCsv(); }
        if (singleLinkedRequested) { singleLinkedRequested = false; ScanSingleLinked(); }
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
        DrawSingleLinked();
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
        ImGui.SetNextWindowSize(new Vector2(1000, 680), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Gearset Inspector Settings", ref settingsOpen))
        {
            ImGui.Checkbox("Enable gearset tooltips", ref tooltips);
            if (ImGui.Checkbox("Include unowned replacement recommendations", ref includeUnowned)) scanRequested = true;
            
            if (ImGui.Button("Export Armoury Chest CSV")) exportRequested = true;
            ImGui.TextWrapped(exportStatus);
            if (ImGui.Button("Show Single-Linked Gear")) { singleLinkedOpen = true; singleLinkedRequested = true; }
            ImGui.Separator();
            ImGui.TextUnformatted("Ultimate Consolidation");
            ImGui.TextDisabled("Experimental: synced stat caps not verified.");
            if (ImGui.CollapsingHeader("Sync profiles"))
            for (int i = 0; i < fights.Length; i++) { ImGui.SetNextItemWidth(100); ImGui.InputInt(fights[i] + " item level sync", ref sync[i]); }
            if (ImGui.Button("Scan potential consolidations")) scanRequested = true;
            foreach (var result in consolidation) ImGui.TextWrapped(result);
            ImGui.SameLine();
            ImGui.BeginDisabled(swaps.Count == 0 || requested.HasValue || bulkRequested != null);
            if (ImGui.Button("REPLACE ALL")) {
                bulkPreview = SelectedSwaps();
                ImGui.OpenPopup("Confirm bulk replacement");
            }
            ImGui.EndDisabled();
            foreach (var old in candidateUses.Keys.Where(id => swaps.Any(s => s.Old == id) || (includeUnowned && highest.ContainsKey(id))))
            {
                var group = swaps.Where(s => s.Old == old).ToArray();
                var sheet = data.GetExcelSheet<Item>();
                var held = group.OrderByDescending(s => sheet.GetRow(s.Keep % 1000000).LevelItem.RowId).FirstOrDefault();
                uint best = highest.GetValueOrDefault(old, held.Keep);
                bool useHighest = selectHighest.GetValueOrDefault(old);
                var selected = useHighest ? group.FirstOrDefault(s => s.Keep == best) : held;
                ImGui.PushID((int)old);
                ImGui.Separator();
                if (ImGui.BeginTable("Paths", 3))
                {
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted("Candidate");
                    DrawItemSummary(old);
                    ImGui.TableNextColumn();
                    if (ImGui.RadioButton("Replacement - Held", !useHighest)) selectHighest[old] = false;
                    if (held.Keep != 0) DrawItemSummary(held.Keep);
                    else ImGui.TextWrapped("No compatible item owned");
                    ImGui.TableNextColumn();
                    if (ImGui.RadioButton("Replacement - Highest iLvl", useHighest)) selectHighest[old] = true;
                    if (best != 0) DrawItemSummary(best);
                    else ImGui.TextDisabled("No compatible database item");
                    ImGui.TextWrapped(group.Any(s => s.Keep == best) ? "Held and linked" : "Not available for reassignment");
                    ImGui.EndTable();
                }
                ImGui.TextWrapped("Affected: " + candidateUses[old]);
                ImGui.BeginDisabled(selected.Keep == 0 || requested.HasValue);
                if (ImGui.Button("REPLACE", new Vector2(-1,0)))
                {
                    requested = selected;
                    pending = null;
                    swapStatus = "Replacement queued.";
                }

                ImGui.EndDisabled();
                ImGui.PopID();
            }
            if (ImGui.BeginPopupModal("Confirm bulk replacement"))
            {
                var batch = bulkPreview ?? Array.Empty<(uint Old,uint Keep,string Text)>();
                ImGui.TextWrapped("Review every affected gearset. Synced stat equivalence is not verified. Changes are saved individually; a failure stops the batch.");
                ImGui.TextUnformatted($"{batch.Length} selected swaps; unavailable or conflicting paths excluded.");
                if (ImGui.BeginChild("Bulk review", new Vector2(650,260)))
                    foreach (var s in batch) {
                        ImGui.TextWrapped(ItemName(s.Old) + " -> " + ItemName(s.Keep));
                        ImGui.TextWrapped(s.Text);
                        ImGui.Separator();
                    }
                ImGui.EndChild();
                ImGui.BeginDisabled(batch.Length == 0);
                if (ImGui.Button("Confirm REPLACE ALL")) { bulkRequested = batch; bulkPreview = null; ImGui.CloseCurrentPopup(); }
                ImGui.EndDisabled();
                ImGui.SameLine();
                if (ImGui.Button("Cancel")) { bulkPreview = null; ImGui.CloseCurrentPopup(); }
                ImGui.EndPopup();
            }
            if (showResult) { showResult = false; ImGui.OpenPopup("Replacement result"); }
            if (ImGui.BeginPopupModal("Replacement result"))
            {
                ImGui.TextUnformatted(resultTitle);
                ImGui.TextWrapped(swapStatus);
                if (ImGui.Button("OK")) ImGui.CloseCurrentPopup();
                ImGui.EndPopup();
            }
        }
        ImGui.End();
    }

    private void ScanSingleLinked()
    {
        singleLinkedRows = Array.Empty<(string,uint,string,uint)>();
        try
        {
            if (!client.IsLoggedIn) throw new InvalidOperationException("Log in first.");
            var module = RaptureGearsetModule.Instance();
            if (module == null) throw new InvalidOperationException("Gearsets unavailable.");
            var links = new Dictionary<uint, Dictionary<int,string>>();
            for (int i = 0; i < 100; i++)
            {
                if (!module->IsValidGearset(i)) continue;
                var set = module->GetGearset(i);
                if (set == null || (set->Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0) continue;
                foreach (var item in set->Items)
                {
                    if (item.ItemId == 0) continue;
                    if (!links.TryGetValue(item.ItemId, out var refs))
                        links[item.ItemId] = refs = new Dictionary<int,string>();
                    refs[i] = $"#{i+1:D2} {set->NameString}";
                }
            }
            var sheet = data.GetExcelSheet<Item>();
            singleLinkedRows = links.Where(x => x.Value.Count == 1).Select(x =>
            {
                var row = sheet.GetRow(x.Key % 1000000);
                return (Name: row.Name.ToString() + (x.Key >= 1000000 ? " (HQ)" : ""), Level: row.LevelItem.RowId, Set: x.Value.Values.First(), Id: x.Key);
            }).OrderBy(x => x.Set).ThenBy(x => x.Name).ToArray();
            singleLinkedStatus = $"{singleLinkedRows.Length} single-linked item IDs";
        }
        catch (Exception ex) { singleLinkedStatus = "Scan failed: " + ex.Message; log.Error(ex, "Single-linked gear scan failed"); }
    }

    private void DrawSingleLinked()
    {
        if (!singleLinkedOpen) return;
        ImGui.SetNextWindowSize(new Vector2(760,500), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("Single-Linked Gear", ref singleLinkedOpen))
        {
            if (ImGui.Button("Refresh")) singleLinkedRequested = true;
            ImGui.SameLine();
            ImGui.TextUnformatted(singleLinkedStatus);
            ImGui.TextDisabled("Saved item IDs; duplicate physical copies are not distinguished.");
            if (ImGui.BeginTable("SingleLinkedItems", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
            {
                ImGui.TableSetupColumn("Item");
                ImGui.TableSetupColumn("iLvl");
                ImGui.TableSetupColumn("Gearset");
                ImGui.TableHeadersRow();
                foreach (var row in singleLinkedRows)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextWrapped(row.Name);
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(row.Level.ToString());
                    ImGui.TableNextColumn(); ImGui.TextWrapped(row.Set);
                }
                ImGui.EndTable();
            }
        }
        ImGui.End();
    }

    private void ScanConsolidation()
    {
        consolidation.Clear();
        swaps.Clear();
        highest.Clear();
        candidateUses.Clear();
        selectHighest.Clear();
        pending = null;
        try
        {
            if (!client.IsLoggedIn) throw new InvalidOperationException("Log in first.");
            var module = RaptureGearsetModule.Instance();
            var inventory = InventoryManager.Instance();
            if (module == null || inventory == null) throw new InvalidOperationException("Gear data unavailable.");
            var sets = new List<(string Name, int Fight, HashSet<uint> Ids)>();
            for (int i = 0; i < 100; i++)
            {
                if (!module->IsValidGearset(i)) continue;
                var set = module->GetGearset(i);
                if (set == null || (set->Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0) continue;
                string name = set->NameString.ToString();
                int fight = Array.FindIndex(fights, x => System.Text.RegularExpressions.Regex.IsMatch(name, @"(?<![A-Za-z])" + x + @"(?![A-Za-z])", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                var ids = new HashSet<uint>();
                foreach (var item in set->Items) if (item.ItemId != 0) ids.Add(item.ItemId);
                sets.Add(($"#{i+1:D2} {name}", fight, ids));
            }
            var types = new[]{InventoryType.ArmoryMainHand,InventoryType.ArmoryOffHand,InventoryType.ArmoryHead,InventoryType.ArmoryBody,InventoryType.ArmoryHands,InventoryType.ArmoryLegs,InventoryType.ArmoryFeets,InventoryType.ArmoryEar,InventoryType.ArmoryNeck,InventoryType.ArmoryWrist,InventoryType.ArmoryRings,InventoryType.EquippedItems};
            var owned = new Dictionary<uint,int>();
            foreach (var type in types)
            {
                var container = inventory->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded) throw new InvalidOperationException("Inventory not loaded.");
                for (int i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item == null || item->ItemId == 0) continue;
                    uint key = item->ItemId + ((item->Flags & InventoryItem.ItemFlags.HighQuality) != 0 ? 1000000u : 0u);
                    owned[key] = owned.GetValueOrDefault(key) + 1;
                }
            }
            var sheet = data.GetExcelSheet<Item>();
            var eligible = owned.Keys.Where(k => sets.Any(s => s.Fight >= 0 && s.Ids.Contains(k))).ToArray();
            consolidation.Add($"Detected {sets.Count(s => s.Fight >= 0)} Ultimate gearsets and {eligible.Length} linked item IDs.");
            foreach (uint old in eligible)
            {
                if (owned[old] != 1) continue;
                var uses = sets.Where(s => s.Ids.Contains(old)).ToArray();
                if (uses.Any(s => s.Fight < 0 || sync[s.Fight] <= 0)) continue;
                var a = sheet.GetRow(old % 1000000);
                if (!uses.All(s => a.LevelItem.RowId > sync[s.Fight])) continue;
                candidateUses[old] = string.Join(", ", uses.Select(s => s.Name));
                var keys = Enumerable.Range(0,a.BaseParam.Count).Select(j => a.BaseParam[j].RowId).Where(x => x != 0).ToHashSet();
                uint best = 0;
                uint bestLevel = 0;
                foreach (var candidate in sheet)
                {
                    if (candidate.RowId == a.RowId || candidate.EquipSlotCategory.RowId != a.EquipSlotCategory.RowId || candidate.ClassJobCategory.RowId != a.ClassJobCategory.RowId) continue;
                    if (candidate.LevelEquip > a.LevelEquip || candidate.LevelItem.RowId < a.LevelItem.RowId || candidate.LevelItem.RowId <= bestLevel) continue;
                    if (!uses.All(s => candidate.LevelItem.RowId > sync[s.Fight])) continue;
                    if (!keys.SetEquals(Enumerable.Range(0,candidate.BaseParam.Count).Select(j => candidate.BaseParam[j].RowId).Where(x => x != 0))) continue;
                    if (uses.Any(s => s.Ids.Contains(candidate.RowId) || s.Ids.Contains(candidate.RowId + 1000000))) continue;
                    best = candidate.RowId;
                    bestLevel = candidate.LevelItem.RowId;
                }
                if (best != 0) highest[old] = owned.ContainsKey(best + 1000000) ? best + 1000000 : best;
                foreach (uint keep in eligible)
                {
                    if (keep == old || owned[keep] != 1 || uses.Any(s => s.Ids.Contains(keep))) continue;
                    var b = sheet.GetRow(keep % 1000000);
                    if (a.EquipSlotCategory.RowId != b.EquipSlotCategory.RowId || a.ClassJobCategory.RowId != b.ClassJobCategory.RowId) continue;
                    if (b.LevelEquip > a.LevelEquip || b.LevelItem.RowId < a.LevelItem.RowId) continue;
                    if (!uses.All(s => a.LevelItem.RowId > sync[s.Fight] && b.LevelItem.RowId > sync[s.Fight])) continue;
                    var pa = new Dictionary<uint,int>();
                    var pb = new Dictionary<uint,int>();
                    for (int j = 0; j < a.BaseParam.Count; j++) if (a.BaseParam[j].RowId != 0) pa[a.BaseParam[j].RowId] = a.BaseParamValue[j];
                    for (int j = 0; j < b.BaseParam.Count; j++) if (b.BaseParam[j].RowId != 0) pb[b.BaseParam[j].RowId] = b.BaseParamValue[j];
                    if (old >= 1000000) for (int j = 0; j < a.BaseParamSpecial.Count; j++) if (a.BaseParamSpecial[j].RowId != 0) pa[a.BaseParamSpecial[j].RowId] = pa.GetValueOrDefault(a.BaseParamSpecial[j].RowId) + a.BaseParamValueSpecial[j];
                    if (keep >= 1000000) for (int j = 0; j < b.BaseParamSpecial.Count; j++) if (b.BaseParamSpecial[j].RowId != 0) pb[b.BaseParamSpecial[j].RowId] = pb.GetValueOrDefault(b.BaseParamSpecial[j].RowId) + b.BaseParamValueSpecial[j];
                    if (!pa.Keys.ToHashSet().SetEquals(pb.Keys)) continue;
                    swaps.Add((old, keep, string.Join(", ", uses.Select(s => s.Name))));
                }
            }
            if (swaps.Count == 0 && (!includeUnowned || highest.Count == 0)) consolidation.Add("No candidates under the preliminary filters.");
        }
        catch (Exception ex) { consolidation.Add("Scan failed: " + ex.Message); log.Error(ex, "Consolidation scan failed"); }
    }

    private void DrawItemSummary(uint id)
    {
        var row = data.GetExcelSheet<Item>().GetRow(id % 1000000);
        ImGui.TextWrapped(row.Name.ToString());
        ImGui.TextUnformatted($"i{row.LevelItem.RowId}");
        var stats = new (uint Id,string Name,Vector4 Color)[] {
            (27,"CRT",new Vector4(1,.3f,.3f,1)), (44,"DET",new Vector4(.3f,.65f,1,1)),
            (22,"DH",new Vector4(1,.75f,.2f,1)), (45,"SkS",Vector4.One),
            (46,"SpS",Vector4.One), (19,"TEN",Vector4.One), (6,"PIE",Vector4.One)};
        foreach (var stat in stats)
        {
            int value = 0;
            for (int j=0;j<row.BaseParam.Count;j++) if (row.BaseParam[j].RowId == stat.Id) value += row.BaseParamValue[j];
            if (id >= 1000000) for (int j=0;j<row.BaseParamSpecial.Count;j++) if (row.BaseParamSpecial[j].RowId == stat.Id) value += row.BaseParamValueSpecial[j];
            if (value > 0) ImGui.TextColored(stat.Color, $"{stat.Name} {value} (raw)");
        }
    }

    private string ItemName(uint id) => data.GetExcelSheet<Item>().GetRow(id % 1000000).Name.ToString();

    private (uint Old,uint Keep,string Text)[] SelectedSwaps()
    {
        var sheet = data.GetExcelSheet<Item>();
        var selected = swaps.GroupBy(s => s.Old).Select(g =>
            selectHighest.GetValueOrDefault(g.Key)
                ? g.FirstOrDefault(s => s.Keep == highest.GetValueOrDefault(g.Key))
                : g.OrderByDescending(s => sheet.GetRow(s.Keep % 1000000).LevelItem.RowId).First())
            .Where(s => s.Keep != 0).ToArray();
        var destinations = selected.Select(s => s.Keep).ToHashSet();
        return selected.Where(s => !destinations.Contains(s.Old)).ToArray();
    }

    private bool ApplySwap(uint old, uint keep, string expected)
    {
        try
        {
            if (!client.IsLoggedIn) throw new InvalidOperationException("Log in first.");
            ScanConsolidation();
            if (!swaps.Any(s => s.Old == old && s.Keep == keep && s.Text == expected)) throw new InvalidOperationException("Recommendation changed; review a fresh scan.");
            var module = RaptureGearsetModule.Instance();
            if (module == null) throw new InvalidOperationException("Gearsets unavailable.");
            var targets = new List<(int Set,int Slot)>();
            RaptureGearsetModule.GearsetItem replacement = default;
            bool found = false;
            int sourceSlot = -1;
            for (int i = 0; i < 100; i++)
            {
                if (!module->IsValidGearset(i)) continue;
                var set = module->GetGearset(i);
                if (set == null || (set->Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0) continue;
                for (int j = 0; j < set->Items.Length; j++)
                {
                    var item = set->Items[j];
                    if (item.ItemId == old) targets.Add((i,j));
                    if (item.ItemId == keep)
                    {
                        if (!found) { replacement = item; sourceSlot = j; found = true; }
                        else if (!item.Materia.SequenceEqual(replacement.Materia) || !item.MateriaGrades.SequenceEqual(replacement.MateriaGrades)) throw new InvalidOperationException("Replacement gearset melds disagree.");
                    }
                }
            }
            if (!found || targets.Count == 0) throw new InvalidOperationException("Gearset assignments changed.");
            // Gearset records are independent of the currently equipped job.
            // Only rings may move between different saved equipment slots.
            var sheet = data.GetExcelSheet<Item>();
            var oldRow = sheet.GetRow(old % 1000000);
            var keepRow = sheet.GetRow(keep % 1000000);
            if (oldRow.EquipSlotCategory.RowId != keepRow.EquipSlotCategory.RowId ||
                oldRow.ClassJobCategory.RowId != keepRow.ClassJobCategory.RowId ||
                keepRow.LevelEquip > oldRow.LevelEquip)
                throw new InvalidOperationException("Replacement equipment compatibility changed.");
            // Gearset item array: right and left ring slots are 11 and 12.
            if (targets.Any(t => t.Slot != sourceSlot &&
                !((t.Slot == 11 || t.Slot == 12) && (sourceSlot == 11 || sourceSlot == 12))))
                throw new InvalidOperationException("Incompatible saved equipment slots.");
            bool affectsActive = targets.Any(t => t.Set == module->CurrentGearsetIndex);
            foreach (var target in targets)
            {
                var set = module->GetGearset(target.Set);
                if (set == null || set->Items[target.Slot].ItemId != old)
                    throw new InvalidOperationException("Target gearset changed.");
                foreach (var item in set->Items)
                    if (item.ItemId != 0 && item.ItemId % 1000000 == keep % 1000000)
                        throw new InvalidOperationException("Replacement already present in target gearset.");
            }
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GearsetInspector");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"GearsetBackup-{DateTime.Now:yyyyMMdd-HHmmss-fff}.bin");
            using (var stream = File.Create(path))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(module->CharacterContentId);
                writer.Write(targets.Count);
                foreach (var target in targets)
                {
                    var set = module->GetGearset(target.Set);
                    writer.Write(target.Set);
                    writer.Write(target.Slot);
                    writer.Write(new ReadOnlySpan<byte>(set, sizeof(RaptureGearsetModule.GearsetEntry)));
                }
                stream.Flush(true);
            }
            foreach (var target in targets)
            {
                var set = module->GetGearset(target.Set);
                set->Items[target.Slot] = replacement;
            }
            module->HasChanges = true;
            module->SaveFile(true);
            foreach (var target in targets)
            {
                var saved = module->GetGearset(target.Set);
                if (saved == null || saved->Items[target.Slot].ItemId != keep)
                    throw new InvalidOperationException("Saved slot readback did not match replacement.");
            }
            swapStatus = $"{ItemName(old)} -> {ItemName(keep)}\nUpdated and read back {targets.Count} saved slots; save requested. Backup: {path}. Verify by equipping each affected set.";
            if (affectsActive) swapStatus += "\nActive gearset saved; currently worn equipment is unchanged. Re-equip the set to apply it; do not overwrite it with Update Gear Set.";
            ScanConsolidation();
            return true;
        }
        catch (Exception ex) { swapStatus = "Replacement error: " + ex.Message; log.Error(ex, "Replacement failed"); return false; }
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