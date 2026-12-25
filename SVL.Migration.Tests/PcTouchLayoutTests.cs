#nullable enable
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SVL.Avalonia.Services;
using SVL.Avalonia.ViewModels;
using SVL.Core.Platform.Services;

namespace SVL.Migration.Tests;

[TestClass]
public sealed class PcTouchLayoutTests
{
    [DataTestMethod]
    [DataRow(2800, 1260)]
    [DataRow(1920, 1080)]
    [DataRow(1024, 768)]
    public void PreviewAndSurfaceTargetSameKeys(int w, int h)
    {
        var layout = PcTouchLayout.Standard();
        for (var i = 0; i < layout.Keys.Length; i++)
        {
            var key = layout.Keys[i];
            var preview = key.Resolve(w / 4d, h / 4d);
            Assert.AreEqual(i, layout.HitTest((preview.Left + preview.Size / 2) * 4,
                (preview.Top + preview.Size / 2) * 4, w, h));
        }
        Assert.AreEqual(-1, layout.HitTest(w * .5, h * .5, w, h));
        var edge = new PcTouchKey("E", 1, 0, .24).Resolve(w, h);
        Assert.AreEqual(w, edge.Left + edge.Size, .001);
        Assert.AreEqual(0, edge.Top);
    }

    [TestMethod]
    public async Task ExportImportValidatesSchemaKeysAndInputSize()
    {
        var standard = PcTouchLayout.Standard();
        var copy = await PcTouchLayout.ImportAsync(new MemoryStream(standard.Export()));
        CollectionAssert.AreEqual(standard.Keys, copy.Keys);
        Assert.AreEqual(standard.Name, copy.Name);
        foreach (var bad in new[]
        {
            copy with { Schema = 2 }, copy with { Keys = [] }, copy with { Opacity = 1.01 },
            copy with { Keys = [copy.Keys[0], copy.Keys[0]] },
            copy with { Keys = [new("Execute", .5, .5, .1)] },
            copy with { Keys = [new("A", .5, -.2, .1)] }
        })
            await Assert.ThrowsExceptionAsync<InvalidDataException>(() => PcTouchLayout.ImportAsync(
                new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(bad))));
        Assert.ThrowsException<InvalidDataException>(() => (copy with { Opacity = double.NaN }).Export());
        await Assert.ThrowsExceptionAsync<InvalidDataException>(() =>
            PcTouchLayout.ImportAsync(new MemoryStream(new byte[PcTouchLayout.MaxBytes + 1])));
    }

    [TestMethod]
    public async Task JoystickLayoutRoundTripsAndDoesNotReplaceStandardProfile()
    {
        var dir = Directory.CreateTempSubdirectory("svl-stick-");
        try
        {
            var path = Path.Combine(dir.FullName, "pc-touch.json");
            var vm = new KeymapPageViewModel(path, new TestDialogs());
            Assert.AreEqual(2, vm.ProfileCount);
            Assert.AreEqual(0, vm.ActiveIndex);
            Assert.IsTrue(vm.Layout.Keys.Any(k => k.IsStick));
            vm.AddJoystickProfileCommand.Execute(null);
            vm.Move(.21, .7);
            vm.ResizeCommand.Execute("+");
            var saved = PcTouchProfiles.Load(path);
            Assert.AreEqual(2, saved.Active);
            CollectionAssert.AreEqual(PcTouchLayout.Standard().Keys, saved.Profiles[1].Keys);
            var layout = await PcTouchLayout.ImportAsync(new MemoryStream(saved.Current.Export()));
            Assert.IsTrue(layout.Keys[0].IsStick);
            Assert.AreEqual(.4, layout.Keys[0].Size, .00001);
            vm.Rebind("E");
            Assert.AreEqual("E", vm.SelectedKey.Key);
            Assert.AreEqual(1, vm.Layout.Keys.Count(k => k.IsStick));
            vm.Rebind("摇杆");
            Assert.IsTrue(vm.SelectedKey.IsStick);
            vm.Layout.Validate();
            Assert.ThrowsException<InvalidDataException>(() => (layout with
                { Keys = [new(PcTouchKey.Stick, .5, .5, .56)] }).Validate());
        }
        finally { dir.Delete(true); }
    }

    [DataTestMethod]
    [DataRow(0, 0, PcMovement.None)]
    [DataRow(5, -7, PcMovement.None)]
    [DataRow(0, -80, PcMovement.Up)]
    [DataRow(70, -60, PcMovement.Up | PcMovement.Right)]
    [DataRow(90, 10, PcMovement.Right)]
    [DataRow(700, 800, PcMovement.Down | PcMovement.Right)]
    [DataRow(-5, 90, PcMovement.Down)]
    [DataRow(-75, 80, PcMovement.Down | PcMovement.Left)]
    [DataRow(-80, -5, PcMovement.Left)]
    [DataRow(-90, -90, PcMovement.Up | PcMovement.Left)]
    public void StickTracksEightDirectionsAndClampsToCircle(int x, int y, PcMovement expected)
    {
        var stick = PcStickPosition.FromTouch(new(100, 50, 200), 200 + x, 150 + y);
        Assert.AreEqual(expected, stick.Movement);
        Assert.IsTrue(stick.X * stick.X + stick.Y * stick.Y <= 1.000001);
    }

    [TestMethod]
    public void FingersOwnSeparateStickButtonAndMouseUntilRelease()
    {
        var layout = PcTouchLayout.WithJoystick();
        var input = new PcTouchInput(layout);
        input.Begin(5, 310, 735, 2000, 1000);
        input.Begin(7, 1680, 810, 2000, 1000);
        input.Begin(1, 1000, 500, 2000, 1000);
        input.Begin(4, 390, 735, 2000, 1000);
        Assert.IsFalse(input.OwnsKey(4));
        Assert.AreEqual(1, input.MouseId);
        Assert.IsTrue(input.Move(5, 440, 620, 2000, 1000));
        Assert.AreEqual(PcMovement.Up | PcMovement.Right, input.Stick.Movement);
        Assert.IsTrue(input.Held(1));
        input.End(1);
        Assert.IsTrue(input.Move(5, 200, 735, 2000, 1000));
        Assert.AreEqual(PcMovement.Left, input.Stick.Movement);
        input.End(5);
        Assert.AreEqual(PcMovement.None, input.Stick.Movement);
        Assert.IsTrue(input.Held(1));
        input.Reset();
        Assert.IsFalse(input.Held(1));
        input.Begin(2, 310, 735, 2000, 1000, keysEnabled: false);
        Assert.AreEqual(2, input.MouseId);
        Assert.AreEqual(-1, layout.HitTest(120, 550, 2000, 1000));
    }

    [TestMethod]
    public void SlideBetweenDirectionKeysDoesNotClickOrStealActionButton()
    {
        var input = new PcTouchInput(PcTouchLayout.Standard());
        input.Begin(8, 290, 580, 2000, 1000);
        input.Begin(9, 1680, 810, 2000, 1000);
        Assert.IsTrue(input.Held(0));
        Assert.IsTrue(input.Move(8, 300, 735, 2000, 1000));
        Assert.IsFalse(input.Held(0));
        Assert.IsTrue(input.Move(8, 460, 735, 2000, 1000));
        Assert.IsTrue(input.Held(3));
        Assert.IsTrue(input.Move(8, 1680, 810, 2000, 1000));
        input.End(9);
        Assert.IsFalse(input.Held(4));
        Assert.AreEqual(-1, input.MouseId);
        input.Reset();
        Assert.IsFalse(input.OwnsKey(8));
    }

    [TestMethod]
    public async Task EditsPersistAndManageProfilesWithFullScreenState()
    {
        var dir = Directory.CreateTempSubdirectory("svl-touch-");
        try
        {
            var path = Path.Combine(dir.FullName, "pc-touch.json");
            var dialogs = new TestDialogs { InputResult = "我的摇杆布局" };
            var vm = new KeymapPageViewModel(path, dialogs);
            Assert.IsFalse(vm.IsFullScreenEditing);
            vm.EnterFullScreenEditCommand.Execute(null);
            Assert.IsTrue(vm.IsFullScreenEditing);
            vm.ToggleEditorToolbarCommand.Execute(null);
            Assert.IsFalse(vm.IsEditorToolbarExpanded);
            vm.ExitFullScreenEditCommand.Execute(null);
            Assert.IsFalse(vm.IsFullScreenEditing);

            vm.SelectProfileCommand.Execute(1); // 切换到双手布局
            Assert.AreEqual(1, vm.ActiveIndex);
            vm.AddProfile(vm.Layout);
            vm.Selected = 0;
            vm.Rebind("A");
            vm.Move(.32, .43);
            vm.AddKeyCommand.Execute(null);
            var read = PcTouchProfiles.Load(path);
            Assert.AreEqual(3, read.Profiles.Length);
            Assert.AreNotEqual(read.Profiles[1].Name, read.Current.Name);
            Assert.AreEqual("W", read.Profiles[1].Keys[0].Key);
            Assert.AreEqual(new PcTouchKey("A", .32, .43, .14), read.Current.Keys[0]);
            Assert.AreEqual("W", read.Current.Keys[1].Key);
            Assert.AreEqual(PcTouchLayout.Standard().Keys.Length + 1, read.Current.Keys.Length);

            // 重命名并确认删除
            await vm.RenameProfileCommand.ExecuteAsync(null);
            Assert.AreEqual("我的摇杆布局", vm.Name);
            dialogs.Confirm = false;
            await vm.DeleteProfileCommand.ExecuteAsync(null);
            Assert.AreEqual(3, PcTouchProfiles.Load(path).Profiles.Length);
            dialogs.Confirm = true;
            await vm.DeleteProfileCommand.ExecuteAsync(null);
            Assert.AreEqual(2, PcTouchProfiles.Load(path).Profiles.Length);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void LegacyPresetsUpgradeInPlaceWhileCustomLayoutsStayUnchanged()
    {
        var dir = Directory.CreateTempSubdirectory("svl-legacy-");
        try
        {
            var path = Path.Combine(dir.FullName, "pc-touch.json");
            var legacyStandard = new PcTouchLayout(1, "双手布局", .65,
            [
                new("W", .145, .58, .14), new("A", .06, .735, .14),
                new("S", .145, .89, .14), new("D", .23, .735, .14),
                new("X", .84, .81, .15), new("C", .93, .73, .16),
                new("E", .84, .59, .13), new("Escape", .93, .49, .12)
            ]);
            var legacyJoystick = new PcTouchLayout(1, "摇杆布局", .7,
            [
                new(PcTouchKey.Stick, .155, .735, .39),
                new("X", .84, .81, .15), new("C", .93, .73, .16),
                new("E", .84, .59, .13), new("Escape", .93, .49, .12),
                new("M", .84, .385, .115), new("Tab", .93, .305, .115)
            ]);
            var custom = legacyJoystick with { Name = "自定义方案", Keys = [.. legacyJoystick.Keys.Take(6), new("Tab", .5, .2, .12)] };
            new PcTouchProfiles(1, [legacyStandard, legacyJoystick, custom]).Save(path);

            var loaded = PcTouchProfiles.Load(path);
            Assert.AreEqual(1, loaded.Active);
            CollectionAssert.AreEqual(PcTouchLayout.Standard().Keys, loaded.Profiles[0].Keys);
            CollectionAssert.AreEqual(PcTouchLayout.WithJoystick().Keys, loaded.Profiles[1].Keys);
            Assert.AreEqual(.7, loaded.Profiles[1].Opacity, .0001);
            CollectionAssert.AreEqual(custom.Keys, loaded.Profiles[2].Keys);
            Assert.IsTrue(loaded.Profiles[1].Keys.Any(k => k.Key == "T"));
            Assert.IsTrue(loaded.Profiles[1].Keys.Any(k => k.Key == "M" && k.X == .778 && k.Y == .075));
            Assert.IsTrue(loaded.Profiles[0].Keys.Any(k => k.IsSvlMenu));
            Assert.IsTrue(loaded.Profiles[1].Keys.Any(k => k.IsSvlMenu));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void SvlMenuKeyIsPresentAndUpgradesFromPreviousPreset()
    {
        var dir = Directory.CreateTempSubdirectory("svl-menu-key-");
        try
        {
            var path = Path.Combine(dir.FullName, "pc-touch.json");
            var previousStandard = new PcTouchLayout(1, "双手布局", .65,
            [
                new("W", .145, .58, .14), new("A", .06, .735, .14),
                new("S", .145, .89, .14), new("D", .23, .735, .14),
                new("X", .84, .81, .15), new("C", .93, .73, .16),
                new("Escape", .04, .075, .10), new("Tab", .118, .075, .10),
                new("E", .04, .205, .10), new("T", .118, .205, .10),
                new("M", .778, .075, .10)
            ]);
            new PcTouchProfiles(0, [previousStandard]).Save(path);
            var upgraded = PcTouchProfiles.Load(path);
            Assert.IsTrue(upgraded.Current.Keys.Any(k => k.IsSvlMenu));
            CollectionAssert.AreEqual(PcTouchLayout.Standard().Keys, upgraded.Current.Keys);

            var vm = new KeymapPageViewModel(path, new TestDialogs());
            Assert.IsTrue(vm.Choices.Contains("SVL菜单"));
            vm.ReloadFromDisk();
            Assert.IsTrue(vm.Layout.Keys.Any(k => k.IsSvlMenu));
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public async Task MouseKeysAndExtendedKeyboardChoices_ValidateAndRoundTrip()
    {
        var keys = new PcTouchKey[]
        {
            new(PcTouchKey.MouseLeft, .1, .2, .12),
            new(PcTouchKey.MouseRight, .25, .2, .12),
            new(PcTouchKey.MouseMiddle, .4, .2, .12),
            new(PcTouchKey.MouseWheelUp, .55, .2, .12),
            new(PcTouchKey.MouseWheelDown, .7, .2, .12),
            new("Up", .1, .5, .12),
            new("LeftAlt", .25, .5, .12),
            new("CapsLock", .4, .5, .12),
            new("OemTilde", .55, .5, .12),
            new("PageDown", .7, .5, .12)
        };

        var layout = new PcTouchLayout(1, "鼠标与扩展键", .7, keys);
        layout.Validate();
        Assert.IsTrue(keys.Take(5).All(k => k.IsMouse));
        Assert.IsFalse(keys.Skip(5).Any(k => k.IsMouse));
        Assert.AreEqual("左键", keys[0].Label);
        Assert.AreEqual("右键", keys[1].Label);
        Assert.AreEqual("中键", keys[2].Label);
        Assert.AreEqual("滚轮↑", keys[3].Label);
        Assert.AreEqual("滚轮↓", keys[4].Label);
        Assert.AreEqual("↑", keys[5].Label);
        Assert.AreEqual("Alt", keys[6].Label);
        Assert.AreEqual("Caps", keys[7].Label);
        Assert.AreEqual("`", keys[8].Label);
        Assert.AreEqual("PgDn", keys[9].Label);

        var copy = await PcTouchLayout.ImportAsync(new MemoryStream(layout.Export()));
        CollectionAssert.AreEqual(keys, copy.Keys);
    }

    [TestMethod]
    public void VirtualKeyPicker_ShouldAddSpecificKeyRebindAndSelectExistingWithoutDuplicates()
    {
        var dir = Directory.CreateTempSubdirectory("svl-vk-picker-");
        try
        {
            var path = Path.Combine(dir.FullName, "pc-touch.json");
            var vm = new KeymapPageViewModel(path, new TestDialogs());
            vm.EnterFullScreenEditCommand.Execute(null);
            var initialCount = vm.Layout.Keys.Length;

            // Add mode: pick Right mouse button
            vm.OpenAddKeyPickerCommand.Execute(null);
            Assert.IsTrue(vm.IsKeyPickerOpen);
            Assert.IsTrue(vm.IsKeyPickerAddMode);
            vm.PickVirtualKeyCommand.Execute(PcTouchKey.MouseRight);
            Assert.IsFalse(vm.IsKeyPickerOpen);
            Assert.AreEqual(initialCount + 1, vm.Layout.Keys.Length);
            Assert.AreEqual(PcTouchKey.MouseRight, vm.SelectedKey.Key);
            Assert.IsTrue(vm.IsKeyUsed(PcTouchKey.MouseRight));

            // Add mode: picking an existing key selects it without duplicating
            vm.OpenAddKeyPickerCommand.Execute(null);
            vm.PickVirtualKeyCommand.Execute("E");
            Assert.AreEqual(initialCount + 1, vm.Layout.Keys.Length);
            Assert.AreEqual("E", vm.SelectedKey.Key);

            // Rebind mode: rebind selected E to MouseWheelUp
            vm.OpenRebindPickerCommand.Execute(null);
            Assert.IsTrue(vm.IsKeyPickerOpen);
            Assert.IsFalse(vm.IsKeyPickerAddMode);
            vm.PickVirtualKeyCommand.Execute(PcTouchKey.MouseWheelUp);
            Assert.IsFalse(vm.IsKeyPickerOpen);
            Assert.AreEqual(PcTouchKey.MouseWheelUp, vm.SelectedKey.Key);
            Assert.IsFalse(vm.IsKeyUsed("E"));

            // Exiting fullscreen edit closes picker
            vm.OpenAddKeyPickerCommand.Execute(null);
            Assert.IsTrue(vm.IsKeyPickerOpen);
            vm.ExitFullScreenEditCommand.Execute(null);
            Assert.IsFalse(vm.IsKeyPickerOpen);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void SvlMenuKey_CannotBeRemovedOrReplaced_ButCanBeDraggedAndClamped()
    {
        var dir = Directory.CreateTempSubdirectory("svl-menu-protect-");
        try
        {
            var path = Path.Combine(dir.FullName, "pc-touch.json");
            var vm = new KeymapPageViewModel(path, new TestDialogs());
            var svlIndex = Array.FindIndex(vm.Layout.Keys, k => k.IsSvlMenu);
            Assert.IsTrue(svlIndex >= 0);

            vm.Selected = svlIndex;
            Assert.IsFalse(vm.CanRemoveSelectedKey);
            Assert.IsFalse(vm.CanRebindSelectedKey);

            var countBefore = vm.Layout.Keys.Length;
            vm.RemoveKeyCommand.Execute(null);
            Assert.AreEqual(countBefore, vm.Layout.Keys.Length);
            Assert.IsTrue(vm.SelectedKey.IsSvlMenu);

            vm.Rebind("F");
            Assert.IsTrue(vm.SelectedKey.IsSvlMenu);
            Assert.IsFalse(vm.IsKeyUsed("F"));

            vm.OpenRebindPickerCommand.Execute(null);
            Assert.IsFalse(vm.IsKeyPickerOpen);

            vm.Move(.6, .4);
            Assert.AreEqual(.6, vm.SelectedKey.X, .0001);
            Assert.AreEqual(.4, vm.SelectedKey.Y, .0001);
            var reloaded = PcTouchProfiles.Load(path).Current.Keys.First(k => k.IsSvlMenu);
            Assert.AreEqual(.6, reloaded.X, .0001);
            Assert.AreEqual(.4, reloaded.Y, .0001);

            var clamped = reloaded.WithClampedCenter(-50, 9999, 2000, 1000);
            var box = clamped.Resolve(2000, 1000);
            Assert.AreEqual(0, box.Left, .001);
            Assert.AreEqual(1000, box.Top + box.Size, .001);
        }
        finally { dir.Delete(true); }
    }

    [TestMethod]
    public void PcTouchInput_UpdateLayout_PreservesHeldStickAndButtons()
    {
        var layout = PcTouchLayout.WithJoystick();
        var input = new PcTouchInput(layout);
        // Hold joystick (0) and X button (1)
        input.Begin(5, 310, 735, 2000, 1000);
        input.Begin(7, 1680, 810, 2000, 1000);
        Assert.IsTrue(input.Move(5, 440, 620, 2000, 1000));
        var moveBefore = input.Stick.Movement;
        Assert.AreEqual(PcMovement.Up | PcMovement.Right, moveBefore);
        Assert.IsTrue(input.Held(1));

        // Move SVL menu icon via UpdateLayout while fingers are held
        var movedKeys = layout.Keys.Select(k => k.IsSvlMenu ? k with { X = .5, Y = .25 } : k).ToArray();
        input.UpdateLayout(layout with { Keys = movedKeys });

        Assert.AreEqual(moveBefore, input.Stick.Movement);
        Assert.IsTrue(input.Held(1));
        Assert.IsTrue(input.OwnsKey(5));
        Assert.IsTrue(input.OwnsKey(7));
    }

    [TestMethod]
    public void PcGamepadVibrationPolicy_StopsOnZeroThrottlesActiveAndScalesAmplitude()
    {
        var policy = new PcGamepadVibrationPolicy();

        // Idle zeros are no-ops
        var idle = policy.Update(0f, 0f, 0f, 0f, 100);
        Assert.AreEqual(PcGamepadVibrationAction.None, idle.Action);

        // NaN / negative inputs are sanitized to zero
        var sanitized = policy.Update(float.NaN, -0.5f, float.PositiveInfinity, 0f, 110);
        Assert.AreEqual(PcGamepadVibrationAction.None, sanitized.Action);

        // Active intensity scales to 1..255 amplitude
        var start = policy.Update(0.5f, 0f, 0f, 0f, 200);
        Assert.AreEqual(PcGamepadVibrationAction.Vibrate, start.Action);
        Assert.AreEqual(128, start.Amplitude);
        Assert.AreEqual(PcGamepadVibrationPolicy.DefaultPulseMs, start.DurationMs);

        // Within throttle window and small delta -> None
        var throttled = policy.Update(0.52f, 0f, 0f, 0f, 240);
        Assert.AreEqual(PcGamepadVibrationAction.None, throttled.Action);

        // Large amplitude change bypasses throttle
        var spiked = policy.Update(1.0f, 0f, 0f, 0f, 250);
        Assert.AreEqual(PcGamepadVibrationAction.Vibrate, spiked.Action);
        Assert.AreEqual(255, spiked.Amplitude);

        // After throttle window expires -> refreshes pulse
        var refreshed = policy.Update(0.0f, 1.0f, 0f, 0f, 340);
        Assert.AreEqual(PcGamepadVibrationAction.Vibrate, refreshed.Action);
        Assert.AreEqual(255, refreshed.Amplitude);

        // Zero cancels once, subsequent zero is None
        var stop = policy.Update(0f, 0f, 0f, 0f, 360);
        Assert.AreEqual(PcGamepadVibrationAction.Cancel, stop.Action);
        var stoppedAgain = policy.Update(0f, 0f, 0f, 0f, 380);
        Assert.AreEqual(PcGamepadVibrationAction.None, stoppedAgain.Action);

        // Reset clears active state
        Assert.AreEqual(PcGamepadVibrationAction.Vibrate, policy.Update(0.4f, 0f, 0f, 0f, 400).Action);
        policy.Reset();
        Assert.AreEqual(PcGamepadVibrationAction.None, policy.Update(0f, 0f, 0f, 0f, 420).Action);
    }

    private sealed class TestDialogs : IPlatformDialogBridge
    {
        public bool Confirm;
        public string? InputResult;
        public Task<bool> ShowConfirmAsync(string title, string message) => Task.FromResult(Confirm);
        public Task<string?> ShowInputAsync(string title, string message, string defaultValue) => Task.FromResult(InputResult);
        public Task ShowMessageAsync(string title, string message) => throw new NotSupportedException();
    }
}
