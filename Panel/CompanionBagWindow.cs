using System;
using System.IO;
using System.Linq;
using Candide;
using Candide.CandideUI;
using Candide.CandideUI.Components;
using Candide.CandideUI.Containers;
using Candide.CandideUI.UiInput;
using Candide.GameModels;
using Candide.Scene;
using Candide.Input;
using Candide.Input.InputManagers;
using Candide.Multiplayer.Services;
using Candide.PlayerMode;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using RomesteadCompanion;
using XnaVector = Microsoft.Xna.Framework.Vector2;

namespace RomesteadPanel;

internal static class CompanionBagWindow
{
    const string InputBlocker = "RomesteadCompanion.Inventory";
    static string address;
    static bool keyHeld, holdBlock;
    static NativeCompanionInventory view;
    static long nextPoll, sentAt;
    static Guid pending;
    static CandideWindow prompt;
    static TranslationCenteredTextLayout promptText;

    public static bool Open => view != null;
    public static BagSnapshot Current { get; private set; }

    public static void Tick()
    {
        KeyboardState keys;
        try { keys = Keyboard.GetState(); }
        catch (InvalidOperationException) { Reset(); return; }
        Tick(keys, Globals.IsGameFocused);
    }

    internal static void Tick(KeyboardState keys, bool focused)
    {
        bool e = keys.IsKeyDown(Keys.E);
        bool pressed = e && !keyHeld;
        keyHeld = e;
        if (holdBlock && !e) ReleaseBlock();
        if (!focused || !GameAvailable())
        {
            Reset();
            return;
        }
        if (!Open && (keys.IsKeyDown(Keys.LeftControl) || keys.IsKeyDown(Keys.RightControl))) return;
        long now = CompanionBag.Now;
        if (now >= nextPoll || pressed)
        {
            nextPoll = now + 150;
            var next = FindNearby(now);
            if (Open && (next == null || Current?.Session != next.Session || Current.World != next.World))
                Close();
            Current = next;
            address = next == null ? null : CompanionBag.Address(next.Game, next.Port, next.Leader, next.Player, next.Entity);
            if (pending != Guid.Empty && next?.Reply == pending)
            {
                pending = Guid.Empty;
                PlayerWarningMessage.Add(next.Message);
            }
            else if (pending != Guid.Empty && now - sentAt > 3500)
            {
                pending = Guid.Empty;
                PlayerWarningMessage.Add("没有收到随从回执，请核对背包。");
            }
        }

        if (Open && pressed)
        {
            Close();
            PlayerControllerKeyBinds.InputBlockers.Add(InputBlocker);
            holdBlock = true;
        }
        else if (!Open && pressed && CanOpen())
        {
            try
            {
                PlayerControllerKeyBinds.InputBlockers.Add(InputBlocker);
                view = new NativeCompanionInventory(Globals.Game.ModeManager.CandideDesktop, Current, Close);
                view.Show(Current);
            }
            catch (Exception error) { OpenFailed(error); }
        }
        else if (Open)
        {
            if (view.HasInventoryInput)
                InputManager.ConsumePress(InputAction.Ui_InteractionOverlay_Inventory_Drop);
            try
            {
                if (InputManager.IsPressed(InputAction.OpenInventory) &&
                    !UiInputSystem.IsInputFocusingTextField && CandideExtendedInteractionsHandler.DraggedContent == null)
                {
                    InputManager.ConsumePress(InputAction.OpenInventory);
                    view.TogglePlayerInventory();
                }
                view.Update(Current);
            }
            catch (Exception error) { OpenFailed(error); }
        }
        UpdatePrompt();
    }

    static void OpenFailed(Exception error)
    {
        Close();
        StartupHook.Log("随从原生背包：" + error.GetBaseException());
        PlayerWarningMessage.Add("无法打开随从背包。");
    }

    static bool GameAvailable()
    {
        var state = ConnectService.State;
        if (state.Step != ConnectionStep.Playing || !state.IsClientHosting ||
            Globals.Game is not { WorldCanSeeInput: true, ModeManager: StandardModeManager } || Globals.Game.Terminal?.Active == true ||
            GameSceneManager.GameSceneGame?.CurrentScene is not CandideEngine ||
            state.Config is not { Offline: false } cfg || !cfg.NetworkLib.UsingLiteNetLib ||
            GameState.LocalPlayer?.Character is not { Dead: false, Entity: { Removed: false, Health: > 0 } } ||
            PlayerControllerKeyBinds.InputBlockers.Any(b => b != InputBlocker)) return false;
        if (Open) return true;
        var layers = InputManager.ActiveLayers;
        bool playerInventoryOpen = PlayerInventoryOpen;
        for (int i = 0; i < layers.Length; i++)
            if (layers[i] && i != (int)InputLayer.UiInteractionOverlay &&
                !(playerInventoryOpen && i == (int)InputLayer.UiNavigationOverlay)) return false;
        return true;
    }

    static bool PlayerInventoryOpen => PlayerUi.InventoryWindow?.Desktop == Globals.Game?.ModeManager?.CandideDesktop &&
        PlayerUi.InventoryWindow is { Visible: true };

    static bool CanOpen()
    {
        if (Current == null || holdBlock ||
            UiInputSystem.IsInputFocusingTextField ||
            CandideExtendedInteractionsHandler.DraggedContent != null ||
            PlayerUi.AnyNonOverlayOpen(Globals.Game.ModeManager.CandideDesktop, skipTopBar: true, skipInventory: true)) return false;
        if (PlayerInventoryOpen) return true;
        var controller = Globals.Game?.PlayerController;
        if (controller?.StateMachine?.CurrentStateName != "NormalState" || controller.InteractionLock) return false;
        var other = controller.NextInteraction;
        return other == null || (other.Type == null && other.HoldType == null);
    }

    static BagSnapshot FindNearby(long now)
    {
        var game = GameState.GameDescription?.GameId ?? Guid.Empty;
        var world = GameState.CurrentWorld?.Id ?? Guid.Empty;
        if (game == Guid.Empty || world == Guid.Empty) return null;
        var owner = GameState.LocalPlayer.Character.Entity;
        if (owner.WorldId != world) return null;
        int leader = GameState.LocalPlayerId;
        int port = ConnectService.State.Port;
        float limit = CompanionBag.Reach * CompanionBag.Reach;
        BagSnapshot closest = null;
        foreach (var pair in GameState.PlayerCharacters)
        {
            var player = pair.Value;
            if (pair.Key == leader || player.Dead || player.Entity is not { Removed: false } entity || entity.Health <= 0 ||
                player.Character.WorldId != world || entity.WorldId != world) continue;
            float distance = XnaVector.DistanceSquared(owner.Position2, entity.Position2);
            if (distance > limit || (Open && Current?.Entity != entity.Id)) continue;
            string path = CompanionBag.Address(game, port, leader, pair.Key, entity.Id);
            var bag = CompanionBag.Read<BagSnapshot>(path + ".json");
            if (bag?.Game != game || bag.Port != port || bag.Leader != leader || bag.Player != pair.Key ||
                bag.World != world || bag.Entity != entity.Id || bag.Role != player.Character.Name ||
                bag.Session == Guid.Empty || bag.Slots == null || !CompanionBag.IsFresh(bag.Updated, now)) continue;
            closest = bag;
            limit = distance;
        }
        return closest;
    }

    internal static bool Submit(BagSlot from, BagSlot destination)
    {
        if (from == null || from.Item == Guid.Empty || from.EquipmentType == 0 || from.Section == BagSection.Trash) return false;
        if (from.Section == BagSection.Pack)
        {
            if (destination == null || destination.Section is not (BagSection.Equipment or BagSection.Secondary) ||
                destination.EquipmentType != from.EquipmentType) return false;
        }
        else if (destination != null) return false;
        return Submit(BagAction.Equipment, null, from, destination);
    }

    internal static bool Submit(BagAction action, string recipe = null) => Submit(action, recipe, null, null);

    static bool Submit(BagAction action, string recipe, BagSlot from, BagSlot destination)
    {
        if (!Open || Current == null || address == null || pending != Guid.Empty || !Globals.IsGameFocused || !GameAvailable()) return false;
        long now = CompanionBag.Now;
        var latest = FindNearby(now);
        if (latest?.Session != Current.Session || latest.Revision != Current.Revision ||
            (from != null && !latest.Slots.Contains(from)) || (destination != null && !latest.Slots.Contains(destination))) return false;
        if (action != BagAction.Equipment && latest.Recipes == null) return false;
        if (action == BagAction.Craft && !latest.Recipes.Contains(recipe)) return false;
        var command = new BagCommand(Guid.NewGuid(), latest.Session, latest.World, latest.Revision, now,
            from?.Section ?? BagSection.Pack, from?.Index ?? -1, from?.Item ?? Guid.Empty,
            destination?.Section ?? BagSection.Pack, destination?.Index ?? -1) { Action = action, Recipe = recipe };
        try
        {
            CompanionBag.Write(address + ".command", command);
            pending = command.Id;
            sentAt = now;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PlayerWarningMessage.Add("无法联系随从。");
            return false;
        }
    }

    static void UpdatePrompt()
    {
        if (Open || !CanOpen()) { ClosePrompt(); return; }
        var desktop = Globals.Game.ModeManager.CandideDesktop;
        if (prompt?.Desktop != desktop)
        {
            ClosePrompt();
            prompt = new CandideWindow(WindowGraphics.Dark)
            {
                Width = 190, Height = 24, Padding = new CandideThickness(0),
                IsHud = true, RejectsNavigationFocus = true
            };
            promptText = new TranslationCenteredTextLayout(190, 24)
            {
                TextStyle = CandideTextStyle.MainOutline, TextColor = new Color(246, 234, 211),
                RejectsNavigationFocus = true
            };
            prompt.SetChild(promptText);
            PlayerUi.OverlayWindows.Add(prompt);
            prompt.Show(desktop);
        }
        promptText.Text = "E  ·  " + Current.Role + " 的背包";
        prompt.Left = (desktop.Bounds.Width - 190 * CandideUiSystem.Scale) / 2;
        prompt.Top = (int)(desktop.Bounds.Height * .74f);
    }

    static void ClosePrompt()
    {
        if (prompt == null) return;
        PlayerUi.OverlayWindows.Remove(prompt);
        prompt.Close();
        prompt = null;
        promptText = null;
    }

    static void ReleaseBlock()
    {
        PlayerControllerKeyBinds.InputBlockers.Remove(InputBlocker);
        holdBlock = false;
    }

    static void Close()
    {
        var old = view;
        view = null;
        pending = Guid.Empty;
        ReleaseBlock();
        old?.Close();
    }

    public static void Reset()
    {
        ClosePrompt();
        Close();
        Current = null;
        address = null;
    }
}
