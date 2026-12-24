#if SVL_A7_PCSMAPI_HARMONY || SVL_PCSMAPI_HARMONY
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using SVL.Core.Platform.Services;

namespace SVL.Android;

internal static class SvlPcScaledMenuCompat
{
    private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance |
        BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly HashSet<Assembly> Installed = new();
    private static Func<(int, int, int, int, bool)>? _readViewport;

    internal static void Install(Assembly assembly, bool gmcm, Action<string> log)
    {
        lock (Installed)
            if (!Installed.Add(assembly)) return;

        var harmony = new Harmony("io.qzz.svl.scaled-menu");
        void Patch(string typeName, string method, string hook, bool postfix = false)
        {
            try
            {
                var target = assembly.GetType(typeName)?.GetMethod(method, Members);
                if (target is null) return;
                var patch = new HarmonyMethod(typeof(SvlPcScaledMenuCompat).GetMethod(hook, Members)!);
                if (postfix) harmony.Patch(target, postfix: patch);
                else harmony.Patch(target, transpiler: patch);
                log($"Scaled UI: {typeName}.{method}.");
            }
            catch (Exception ex) { log($"Scaled UI skipped {typeName}.{method}: {ex.Message}"); }
        }

        if (gmcm)
        {
            Patch("GenericModConfigMenu.Mod", "SetupTitleMenuButton", nameof(UseUiViewport));
            Patch("GenericModConfigMenu.Mod", "OnWindowResized", nameof(UseUiViewport));
            Patch("SpaceShared.UI.RootElement", "get_Width", nameof(UseUiViewport));
            Patch("SpaceShared.UI.RootElement", "get_Height", nameof(UseUiViewport));
            // OnUpdateTicking runs outside Game1's UI scope, even on the title screen.
            foreach (var widget in new[] { "Element", "Dropdown", "Scrollbar" })
                Patch("SpaceShared.UI." + widget, "Update", nameof(UseUiMouse));
            Patch("SpaceShared.UI.Button", "Draw", nameof(RemoveWidgetCursor));
            Patch("SpaceShared.UI.Checkbox", "Draw", nameof(RemoveWidgetCursor));
            return;
        }

        Patch("StardewValley.Menus.TitleMenu", "gameWindowSizeChanged", nameof(UseUiViewport));
        Patch("StardewValley.Menus.TitleMenu", "update", nameof(UseTitleButtonWidth));
        try
        {
            var box = assembly.GetType("StardewValley.Menus.DayTimeMoneyBox");
            if (box is not null)
            {
                var zoomTranspiler = new HarmonyMethod(typeof(SvlPcScaledMenuCompat).GetMethod(nameof(UseScaledMinZoom), Members)!);
                var click = box.GetMethod("receiveLeftClick", Members);
                if (click is not null)
                {
                    harmony.Patch(click, transpiler: zoomTranspiler);
                    log("Scaled UI: DayTimeMoneyBox.receiveLeftClick (min zoom).");
                }
                var draw = box.GetMethods(Members).FirstOrDefault(m => m.Name == "draw" && m.GetParameters().Length == 1);
                if (draw is not null)
                {
                    harmony.Patch(draw, transpiler: zoomTranspiler);
                    log("Scaled UI: DayTimeMoneyBox.draw (min zoom).");
                }
            }
        }
        catch (Exception ex) { log($"Scaled zoom button skipped: {ex.Message}"); }
        try
        {
            var game = assembly.GetType("StardewValley.Game1", throwOnError: true)!;
            var world = Expression.Field(null, game, "viewport");
            var ui = Expression.Field(null, game, "uiViewport");
            var ctor = typeof(ValueTuple<int, int, int, int, bool>).GetConstructors().Single();
            _readViewport = Expression.Lambda<Func<(int, int, int, int, bool)>>(Expression.New(ctor,
                Expression.PropertyOrField(world, "Width"), Expression.PropertyOrField(world, "Height"),
                Expression.PropertyOrField(ui, "Width"), Expression.PropertyOrField(ui, "Height"),
                Expression.Field(null, game, "uiMode"))).Compile();
            Patch("StardewValley.Event", "skipBounds", nameof(AdjustSkipBounds), postfix: true);
            Patch("StardewValley.Event", "drawAfterMap", nameof(AllowTouchSkip));
            Patch("StardewValley.Event", "receiveMouseClick", nameof(AllowTouchSkip));
        }
        catch (Exception ex) { log($"Scaled event UI unavailable: {ex.Message}"); }
    }

    private static IEnumerable<CodeInstruction> UseUiMouse(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.opcode == OpCodes.Call && op.operand is MethodInfo getter &&
                getter.DeclaringType?.FullName == "StardewValley.Game1" &&
                getter.Name is "getMouseX" or "getMouseY" or "getOldMouseX" or "getOldMouseY" &&
                getter.GetParameters().Length == 0 &&
                getter.DeclaringType.GetMethod(getter.Name, Members, [typeof(bool)]) is { } uiGetter)
            {
                // Keep branch targets on the first instruction of the replacement.
                op.opcode = OpCodes.Ldc_I4_1;
                op.operand = null;
                yield return op;
                yield return new CodeInstruction(OpCodes.Call, uiGetter);
                continue;
            }
            yield return op;
        }
    }

    // TitleMenu and the two GMCM menu classes already draw the cursor. A second
    // draw in the widget's Rendered callback uses the world mouse coordinates.
    private static IEnumerable<CodeInstruction> RemoveWidgetCursor(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.opcode == OpCodes.Call && op.operand is MethodInfo { Name: "drawMouse", IsStatic: false } draw &&
                draw.DeclaringType?.FullName == "StardewValley.Menus.IClickableMenu" &&
                draw.ReturnType == typeof(void) && draw.GetParameters().Length == 3)
            {
                op.opcode = OpCodes.Pop;
                op.operand = null;
                yield return op;
                for (var i = 0; i < 3; i++) yield return new CodeInstruction(OpCodes.Pop);
                continue;
            }
            yield return op;
        }
    }

    // Change only the known UI layout sites, never the game's world viewport.
    private static IEnumerable<CodeInstruction> UseUiViewport(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            if (op.opcode == OpCodes.Ldsflda && op.operand is FieldInfo { Name: "viewport" } field &&
                field.DeclaringType?.FullName == "StardewValley.Game1" &&
                field.DeclaringType.GetField("uiViewport", Members) is { IsStatic: true } ui &&
                ui.FieldType == field.FieldType)
                op.operand = ui;
            yield return op;
        }
    }

    // Loading startup preferences moves windowedButton a second time. On desktop
    // the game clamps it to the monitor edge. Android has one surface, whose
    // display bounds may still be in scaled back-buffer pixels, not UI units.
    private static IEnumerable<CodeInstruction> UseTitleButtonWidth(IEnumerable<CodeInstruction> instructions)
    {
        var code = UseUiViewport(instructions).ToList();
        for (var i = 2; i + 8 < code.Count; i++)
        {
            if (code[i - 2].operand is not FieldInfo { Name: "uiViewport" } ||
                code[i - 1].operand is not MethodInfo { Name: "get_Width" } ||
                code[i].operand is not MethodInfo { Name: "Min" } min || min.DeclaringType != typeof(Math) ||
                min.ReturnType != typeof(int) ||
                code[i + 6].operand is not FieldInfo { Name: "X" } ||
                code[i + 8].operand is not FieldInfo { Name: "windowedButton" }) continue;
            code[i].operand = typeof(SvlPcScaledMenuCompat).GetMethod(nameof(TitleButtonWidth), Members)!;
        }
        return code;
    }

    private static int TitleButtonWidth(int displayWidth, int uiWidth) => uiWidth > 0 ? uiWidth : displayWidth;

    private static float GetMinZoomLevel() => SvlPcGraphicsApiCompat.MinZoomLevel;

    private static IEnumerable<CodeInstruction> UseScaledMinZoom(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var getMinZoom = typeof(SvlPcScaledMenuCompat).GetMethod(nameof(GetMinZoomLevel), Members)!;
        for (var i = 0; i < code.Count; i++)
        {
            if (code[i].opcode != OpCodes.Ldc_R4 || code[i].operand is not float f || MathF.Abs(f - 0.75f) >= 0.001f)
                continue;

            var afterGetter = i > 0 && code[i - 1].operand is MethodInfo { Name: "get_desiredBaseZoomLevel" };
            var beforeMaxSet = false;
            if (!afterGetter)
            {
                var limit = Math.Min(code.Count - 1, i + 7);
                for (var k = i + 1; k < limit; k++)
                {
                    if (code[k].operand is MethodInfo { Name: "Max" } max && max.DeclaringType == typeof(Math) &&
                        code[k + 1].operand is MethodInfo { Name: "set_desiredBaseZoomLevel" })
                    {
                        beforeMaxSet = true;
                        break;
                    }
                }
            }

            if (afterGetter || beforeMaxSet)
            {
                code[i].opcode = OpCodes.Call;
                code[i].operand = getMinZoom;
            }
        }
        return code;
    }

    private static void AdjustSkipBounds(ref Rectangle __result)
    {
        if (_readViewport is null || __result.Width != 88 || __result.Height != 60) return;
        var (w, h, uw, uh, uiMode) = _readViewport();
        if (w <= 0 || h <= 0) return;
        var r = PcDisplayOptions.EventSkipBounds(w, h, uw, uh, uiMode);
        __result = new Rectangle(r.X, r.Y, r.Width, r.Height);
    }

    // The virtual controls can enable controller navigation. Keep the touch
    // button available without bypassing the game's skippable/skipped checks.
    private static IEnumerable<CodeInstruction> AllowTouchSkip(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var op in instructions)
        {
            yield return op;
            if (op.operand is MethodInfo { Name: "get_SnappyMenus" } getter &&
                getter.DeclaringType?.FullName == "StardewValley.Options" && getter.ReturnType == typeof(bool))
            {
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldc_I4_0);
            }
        }
    }
}
#endif
