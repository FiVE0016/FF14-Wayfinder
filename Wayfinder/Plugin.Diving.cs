using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace Wayfinder;

internal sealed partial class WayNavigation
{
    internal bool NativeWater(long now)
    {
        if (Running || Stopping || disposed) return false;
        var state = Snapshot(now);
        return !state.Yield && !sparrow.Busy(sp) && SpatialEngine(state, false) == LocalToolkit.NavigationEngine.None &&
            (state.CanSubmit(LocalToolkit.NavigationEngine.Vnav) || sparrow.Ready(sp));
    }

    private SeVirtualKey waterKey;
    private KeyModifierFlag waterMods;
    private const KeyStateFlags Pulse = KeyStateFlags.Pressed | KeyStateFlags.Down;

    // Only the current frame of game input is used. Never send an OS key,
    // edit keybinds or hold a chord while a text field is active.
    internal unsafe void ClearWaterKey()
    {
        if (waterKey == SeVirtualKey.NO_KEY) return;
        var key = waterKey;
        waterKey = SeVirtualKey.NO_KEY;
        var ui = UIInputData.Instance();
        if (ui == null || (int)key >= ui->KeyboardInputs.KeyState.Length) return;
        ref var value = ref ui->KeyboardInputs.KeyState[(int)key];
        if (value == Pulse && GetAsyncKeyState((int)key) >= 0) value = KeyStateFlags.None;
        if (ui->CurrentKeyModifier == waterMods && GetAsyncKeyState(0x10) >= 0 &&
            GetAsyncKeyState(0x11) >= 0 && GetAsyncKeyState(0x12) >= 0) ui->CurrentKeyModifier = KeyModifierFlag.None;
    }

    internal unsafe bool RequestWaterChange(bool surface, long now)
    {
        if (Running || Stopping || ManualMovement || !FreeForInteraction(now)) return false;
        var game = Framework.Instance();
        var input = UIInputData.Instance();
        var ui = RaptureAtkModule.Instance();
        var state = UIState.Instance();
        if (game == null || game->WindowInactive || game->GameWindow == null ||
            game->GameWindow->WindowHandle != GetForegroundWindow() || ui == null || ui->IsTextInputActive() ||
            state == null || !state->IsUnlockLinkUnlocked(340) || input == null || input->Keybinds == null ||
            InputData.MemberFunctionPointers.GetKeybind == null || input->CurrentKeyModifier != KeyModifierFlag.None)
            return false;
        var binding = input->GetKeybind(surface ? InputId.JUMP : InputId.MOVE_DESCENT);
        if (binding == null) return false;
        var keys = input->KeyboardInputs.KeyState;
        foreach (var value in keys)
            if ((value & (KeyStateFlags.Pressed | KeyStateFlags.Held | KeyStateFlags.Down)) != 0) return false;
        foreach (var key in binding->KeySettings)
        {
            if ((int)key.Key < 8 || (int)key.Key >= keys.Length || MovementGate.Bit(key.Key) != 0 ||
                GetAsyncKeyState((int)key.Key) < 0 || key.KeyModifier is not (KeyModifierFlag.None or KeyModifierFlag.Ctrl
                    or KeyModifierFlag.Shift or KeyModifierFlag.Alt)) continue;
            waterKey = key.Key;
            waterMods = key.KeyModifier;
            input->CurrentKeyModifier = waterMods;
            keys[(int)waterKey] = Pulse;
            return true;
        }
        return false;
    }
}

public sealed partial class Plugin
{
    private sealed class DiveLeg(bool exiting)
    {
        internal readonly bool Exiting = exiting;
        internal WaterPassage? Passage;
        internal int Offset, Requests;
        internal long Wait, Due;
    }

    private bool ChangeLayer(SpatialTrip trip, long now, bool offer)
    {
        if (trip.Change is not { } change) return false;
        if (change.Exiting != ride.Diving)
        {
            if (nav.Running || nav.GroundLeg) nav.StopForInteraction(now);
            trip.Change = null;
            trip.Point = trip.Target.Position;
            Note(change.Exiting ? "已确认上浮，继续前往目标。" : "已确认潜水，继续水下路线。");
            if (change.Exiting)
            {
                if (offer) { mapSpatial = null; triedTransport = false; mapWait = now; }
                else ReplanFromHere(now);
            }
            return true;
        }
        if (now < change.Due) return true;
        change.Passage ??= DiveGeometry.Entrance(trip.Target.Position, position, change.Exiting, change.Offset);
        if (change.Passage is not { } link || change.Offset >= 5)
        {
            Recover("未找到可用的潜水层通道，按实际水域重新规划。");
            return true;
        }
        if (!link.Ready(position, change.Exiting))
        {
            var to = link.Approach(change.Exiting);
            var moving = change.Exiting || ride.Flying || ride.InWater
                ? nav.MoveSpatial(position, to, 1.7f, now, change.Exiting, true, ride.Flying)
                : nav.Move(position, to, 1.7f, now);
            if (moving == TravelState.Blocked)
            {
                if (!nav.Exhausted) { Recover(nav.Status); return true; }
                change.Passage = null;
                ++change.Offset;
            }
            else Note(change.Exiting ? "正在靠近水下上浮点。" : "正在靠近可下潜水面。");
            return true;
        }
        if (nav.Running || nav.GroundLeg) { nav.StopForInteraction(now); return true; }
        if (!ReadyAfterStop(now) || !nav.FreeForInteraction(now) || now < typingUntil || gui.GameUiHidden ||
            objects.LocalPlayer is not { IsCasting: false, IsDead: false } || Unsafe(false, true) != null) return true;
        if (change.Wait == 0) change.Wait = now;
        if (change.Requests >= 2 || now - change.Wait >= 9000)
        {
            change.Wait = 0;
            change.Requests = 0;
            change.Passage = null;
            ++change.Offset;
            Note("水层切换尚未确认，调整入水位置。");
            return true;
        }
        if (DiveGeometry.Probe(position) is not { } actual || !actual.Ready(position, change.Exiting) ||
            !change.Exiting && !flags[ConditionFlag.Swimming])
        {
            if (ride.Flying && now - change.Wait >= 1000) RequestLanding();
            return true;
        }
        if (nav.RequestWaterChange(change.Exiting, now))
        {
            ++change.Requests;
            change.Due = now + 4200;
            Note(change.Exiting ? "已请求上浮，等待水层变化。" : "已请求下潜，等待游戏确认。");
        }
        else Note("等待潜水解锁、下降键位或当前输入恢复。");
        return true;
    }
}
