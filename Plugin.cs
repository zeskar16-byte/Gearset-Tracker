using System;
using System.Collections.Generic;
using System.Numerics;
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

    public Plugin(IDalamudPluginInterface pi, IGameGui gui, IClientState client,
        IFramework framework, IPluginLog log)
    {
        this.pi = pi;
        this.gui = gui;
        this.client = client;
        this.framework = framework;
        this.log = log;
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
        matches = null;
        if (failed || !client.IsLoggedIn || gui.GameUiHidden ||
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

    public void Dispose()
    {
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        matches = null;
    }
}