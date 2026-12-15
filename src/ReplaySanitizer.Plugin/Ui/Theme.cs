using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace ReplaySanitizer.Ui;

/// <summary>高难深色主题色板与局部间距。仅在本插件窗口内推入，不改全局 ImGui 样式。</summary>
public static class Theme
{
    public static Vector4 Hex(uint rgb, float alpha = 1f) =>
        new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);

    public static readonly Vector4 WindowBg = Hex(0x16181D);
    public static readonly Vector4 TitleBg = Hex(0x1D2026);
    public static readonly Vector4 TitleBgActive = Hex(0x23272F);
    public static readonly Vector4 ChildBg = Hex(0x1B1E24);
    public static readonly Vector4 CardBg = Hex(0x20242B);
    public static readonly Vector4 Border = Hex(0x2B303A);
    public static readonly Vector4 Frame = Hex(0x22262E);
    public static readonly Vector4 FrameHovered = Hex(0x2A2F39);
    public static readonly Vector4 FrameActive = Hex(0x313744);
    public static readonly Vector4 Button = Hex(0x2A3040);
    public static readonly Vector4 ButtonHovered = Hex(0x343B4D);
    public static readonly Vector4 ButtonActive = Hex(0x3C4558);
    public static readonly Vector4 Primary = Hex(0x2F6FA8);
    public static readonly Vector4 PrimaryHovered = Hex(0x3A80BD);
    public static readonly Vector4 PrimaryActive = Hex(0x2A5F8F);
    public static readonly Vector4 Header = Hex(0x232833);
    public static readonly Vector4 HeaderHovered = Hex(0x2C3240);
    public static readonly Vector4 Selected = Hex(0x24344A);
    public static readonly Vector4 Text = Hex(0xE4E7EB);
    public static readonly Vector4 TextDim = Hex(0x9BA3AE);
    public static readonly Vector4 TextMuted = Hex(0x69717C);
    public static readonly Vector4 Accent = Hex(0x5AA9E6);
    public static readonly Vector4 Ok = Hex(0x5BBF7A);
    public static readonly Vector4 OkBg = Hex(0x18291F);
    public static readonly Vector4 Warn = Hex(0xE3A948);
    public static readonly Vector4 WarnBg = Hex(0x2E2717);
    public static readonly Vector4 Bad = Hex(0xE5605A);
    public static readonly Vector4 BadBg = Hex(0x2E1B1B);
    public static readonly Vector4 Info = Hex(0xB9D6EE);
    public static readonly Vector4 InfoBg = Hex(0x172330);

    private static readonly (ImGuiCol Col, Vector4 Value)[] Colors =
    [
        (ImGuiCol.WindowBg, WindowBg),
        (ImGuiCol.TitleBg, TitleBg),
        (ImGuiCol.TitleBgActive, TitleBgActive),
        (ImGuiCol.ChildBg, ChildBg),
        (ImGuiCol.Border, Border),
        (ImGuiCol.Separator, Border),
        (ImGuiCol.FrameBg, Frame),
        (ImGuiCol.FrameBgHovered, FrameHovered),
        (ImGuiCol.FrameBgActive, FrameActive),
        (ImGuiCol.Button, Button),
        (ImGuiCol.ButtonHovered, ButtonHovered),
        (ImGuiCol.ButtonActive, ButtonActive),
        (ImGuiCol.Header, Selected),
        (ImGuiCol.HeaderHovered, HeaderHovered),
        (ImGuiCol.HeaderActive, Selected),
        (ImGuiCol.TableHeaderBg, Header),
        (ImGuiCol.Text, Text),
        (ImGuiCol.TextDisabled, TextMuted),
        (ImGuiCol.CheckMark, Accent),
    ];

    public static int PushWindowStyle()
    {
        foreach (var (col, value) in Colors)
            ImGui.PushStyleColor(col, value);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 4f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 3f);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 3f);
        ImGui.PushStyleVar(ImGuiStyleVar.PopupRounding, 3f);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10, 10));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(8, 5));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8, 6));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemInnerSpacing, new Vector2(6, 4));
        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(6, 4));
        ImGui.PushStyleVar(ImGuiStyleVar.ChildBorderSize, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        return 12;
    }

    public static void PopWindowStyle(int vars)
    {
        if (vars > 0)
            ImGui.PopStyleVar(vars);
        ImGui.PopStyleColor(Colors.Length);
    }

    public static IDisposable PushPrimaryButton() =>
        ImRaii.PushColor(ImGuiCol.Button, Primary)
            .Push(ImGuiCol.ButtonHovered, PrimaryHovered)
            .Push(ImGuiCol.ButtonActive, PrimaryActive);

    public static uint U32(Vector4 c) => ImGui.GetColorU32(c);

    public static Vector4 Lerp(Vector4 a, Vector4 b, float t) => a + ((b - a) * Math.Clamp(t, 0f, 1f));
}
