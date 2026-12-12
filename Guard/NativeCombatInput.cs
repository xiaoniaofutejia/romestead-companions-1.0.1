using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Candide;
using Candide.ActionInProgress;
using Candide.Entities.PlayerState;
using Candide.Input;
using Candide.Input.InputManagers;
using Candide.Input.InputProviders.Native;
using Candide.UserSettings;
using Microsoft.Xna.Framework;
using Shared.Entity;
using Shared.ActionInProgress;

namespace RomesteadGuard;

/// <summary>Local input device for the dedicated companion client. All calls run on the game thread.</summary>
internal sealed class NativeCombatInput : IInputProvider, IDisposable
{
    // NormalState treats a nonzero stick below sqrt(0.3) as a walk.
    internal static Vector2 MatchLeaderGait(Vector2 direction, EntityWrapper leader) =>
        leader.Acceleration.LengthSquared() < PlayerAnimationController.WalkingVelocityThreshold
            ? direction * .45f : direction;

    // The game polls this slot for digital actions and stick axes on each simulation tick.
    private static readonly FieldInfo ProviderSlot = typeof(InputManager).GetField("_additionalProvider",
        BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(InputManager).FullName, "_additionalProvider");

    private readonly ActionState _attack = new();
    private readonly ActionState _dash = new();
    private readonly ActionState _interact = new();
    private readonly ActionState _grab = new();
    private readonly ActionState _hammer = new();
    private readonly ActionState _cancelWork = new();
    private Guid? _hammerSite, _cancelSite;
    private (Guid Actor, Guid World, Guid Load)? _pendingDrop;
    private int _dropAttempt;
    private float _dropTimer;
    private Vector2 _dropDirection;
    private IInputProvider? _previousProvider;
    private InputProvider _previousDevice;
    private bool _installed;
    private Vector2 _move, _aim;
    private bool _wantAttack, _wantDash, _wantInteract, _wantGrab;
    private readonly bool _trace = Environment.GetEnvironmentVariable("ROMESTEAD_GUARD_TRACE") == "1";
    private long _lastTrace;
    private int _moveReads;

    public void Install()
    {
        if (_installed) return;
        if (ProviderSlot.FieldType != typeof(IInputProvider))
            throw new NotSupportedException("The game input interface has changed.");

        // Physical bindings in this process must not also move or swing the companion.
        // Apply a transient copy, preserving the player's on-disk settings and other clients.
        var bindings = GameUserSettings.KeybindsUserSettings.Clone();
        foreach (var action in new[] { InputAction.Move, InputAction.AimStickPad, InputAction.Attack,
            InputAction.SecondaryAttack, InputAction.Dash, InputAction.Interact, InputAction.GrabPlace,
            InputAction.ActionInProgressOverlay_Interact, InputAction.ActionInProgressOverlay_Cancel })
        {
            var binding = bindings.KeybindMap[action];
            binding.ClearBindings(KeyBindType.All);
            if (binding.AnalogBinding.HasValue)
                binding.AnalogBinding = new AnalogBinding(MouseAxis.None);
        }

        _previousProvider = (IInputProvider?)ProviderSlot.GetValue(null);
        _previousDevice = Globals.InputProvider;
        _installed = true;
        try
        {
            StandardInputProvider.SetKeybinds(bindings.KeybindMap);
            // Prevent automatic Steam-device discovery from replacing this client-local slot.
            Globals.InputProvider = InputProvider.Native;
            ProviderSlot.SetValue(null, this);
            InputManager.ConsumeAll();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Set(Vector2 move, Vector2 aim, bool attack, bool dash, bool interact = false, bool grab = false)
    {
        _move = ClampAxis(move);
        _aim = ClampAxis(aim);
        _wantDash = dash;
        _wantAttack = attack && !dash;
        _wantInteract = interact && !dash && !attack;
        _wantGrab = grab && !dash && !attack && !interact;
        _hammerSite = null;
        if (_trace && Stopwatch.GetElapsedTime(_lastTrace).TotalSeconds >= 3)
        {
            _lastTrace = Stopwatch.GetTimestamp();
            var self = Globals.Game?.Player;
            var controller = Globals.Game?.PlayerController;
            string layers = string.Join(",", Enum.GetValues<InputLayer>().Where(layer => InputManager.ActiveLayers[(int)layer]));
            GuardLog.Write($"input-sample pos={self?.Position2} velocity={self?.Velocity} state={controller?.StateMachine?.CurrentStateName} " +
                $"move={_move} reads={_moveReads} enabled={GameplayAvailable} focus={Globals.IsGameFocused} " +
                $"blockers={string.Join(",", PlayerControllerKeyBinds.InputBlockers)} layers={layers} attack={_wantAttack} dash={_wantDash}");
            _moveReads = 0;
        }
    }

    private static Vector2 ClampAxis(Vector2 axis)
    {
        float length = axis.LengthSquared();
        if (!float.IsFinite(length)) return Vector2.Zero;
        return length > 1f ? axis / MathF.Sqrt(length) : axis;
    }

    public void WorkHammer(Guid site)
    {
        Set(Vector2.Zero, Vector2.Zero, false, false);
        _hammerSite = site;
    }

    public void CancelHammer(Guid site) => _cancelSite = site;

    public void DropWorkMaterial(EntityWrapper self, Guid material)
    {
        _pendingDrop = (self.Id, self.WorldId, material);
        _dropAttempt = 0;
        _dropTimer = 0;
        _dropDirection = Vector2.Zero;
    }

    // The action that acquired this exact load can end during the lifting animation.
    // Wait for the native carry state, then use the regular collision-checked drop action.
    private bool UpdateWorkDrop(bool enabled, float dt, out bool press)
    {
        press = false;
        _dropDirection = Vector2.Zero;
        if (_pendingDrop is not { } pending) return false;
        var self = Globals.Game?.Player;
        if (self == null || self.Id != pending.Actor || self.WorldId != pending.World ||
            self.CarriedId != pending.Load || self.CarriedEntity?.CarrierId != self.Id)
        {
            _pendingDrop = null;
            return false;
        }
        if (!enabled || Globals.Game!.PlayerController.StateMachine.CurrentStateName != "CarryState") return true;
        _dropTimer -= dt;
        if (_dropTimer <= 0)
        {
            _dropTimer = .3f;
            _dropAttempt++;
            press = true;
        }
        // If the first drop was obstructed, face a new side briefly before the next press.
        if (_dropAttempt > 0 && _dropTimer < .10f)
            _dropDirection = ((_dropAttempt - 1) % 4) switch
            {
                0 => Vector2.UnitX * .35f, 1 => Vector2.UnitY * .35f,
                2 => -Vector2.UnitX * .35f, _ => -Vector2.UnitY * .35f
            };
        return true;
    }

    public void Clear()
    {
        Set(Vector2.Zero, Vector2.Zero, false, false);
        _attack.Update(false, 0);
        _dash.Update(false, 0);
        _interact.Update(false, 0);
        _grab.Update(false, 0);
        _hammer.Update(false, 0);
    }

    public void Dispose()
    {
        if (!_installed) return;
        Clear();
        if (ReferenceEquals(ProviderSlot.GetValue(null), this))
            ProviderSlot.SetValue(null, _previousProvider);
        Globals.InputProvider = _previousDevice;
        GameUserSettings.KeybindsUserSettings.ApplySettings();
        _installed = false;
    }

    private static bool GameplayAvailable
    {
        get
        {
            if (Globals.Game?.WorldCanSeeInput != true || PlayerControllerKeyBinds.StopReadingInput) return false;
            var layers = InputManager.ActiveLayers;
            for (int i = 0; i < layers.Length; i++)
            {
                // Hovering an ordinary HUD element activates this layer. The player's
                // own click guard handles attacks there; locomotion and dash remain usable.
                if (i != (int)InputLayer.UiInteractionOverlay && layers[i]) return false;
            }
            return true;
        }
    }

    public void Update(float dt)
    {
        bool enabled = GameplayAvailable;
        bool dropping = UpdateWorkDrop(enabled, dt, out bool drop);
        _attack.Update(enabled && !dropping && _wantAttack, dt);
        _dash.Update(enabled && !dropping && _wantDash, dt);
        _interact.Update(enabled && !dropping && _wantInteract, dt);
        _grab.Update(enabled && (dropping ? drop : _wantGrab), dt);
        var action = Globals.Game?.PlayerController?.CoolerActionInProgress as ConstructActionInProgress;
        bool overlay = InputManager.ActiveLayers[(int)InputLayer.ActionInProgressOverlay];
        bool strike = overlay && action != null && action.ConstructionSite.Id == _hammerSite &&
            action.EventAreas.Any(area => area.Type != ActionInProgressEventType.FailArea &&
                area.StartTime <= action.Timer && action.Timer < area.StartTime + area.Length);
        _hammer.Update(strike, dt);
        _cancelWork.Update(overlay && action != null && action.ConstructionSite.Id == _cancelSite, dt);
        if (action == null || action.ConstructionSite.Id != _cancelSite) _cancelSite = null;
    }

    // An unfocused network client still simulates the world. Its input tick calls
    // StoreStates instead of Update. Sample exactly once along either path.
    public void StoreStates() => Update((float)Globals.GameTime.ElapsedGameTime.TotalSeconds);

    private ActionState? Button(InputAction action) => action switch
    {
        InputAction.Attack => _attack,
        InputAction.Dash => _dash,
        InputAction.Interact => _interact,
        InputAction.GrabPlace => _grab,
        InputAction.ActionInProgressOverlay_Interact => _hammer,
        InputAction.ActionInProgressOverlay_Cancel => _cancelWork,
        _ => null
    };

    public Vector2 GetStickPadAxis(InputAction action)
    {
        if (_trace && action == InputAction.Move) _moveReads++;
        if (!GameplayAvailable) return Vector2.Zero;
        return action switch
        {
            InputAction.Move or InputAction.AimStickPad when _pendingDrop.HasValue => _dropDirection,
            InputAction.Move => _move,
            InputAction.AimStickPad => _aim,
            _ => Vector2.Zero
        };
    }

    public bool IsDown(InputAction action) => Button(action)?.IsDown == true;
    public bool IsPressed(InputAction action) => Button(action)?.IsPressed == true;
    public bool IsReleased(InputAction action) => Button(action)?.IsReleased == true;
    public bool IsUp(InputAction action) => Button(action)?.IsUp ?? true;
    public bool IsHeld(InputAction action) => Button(action)?.IsHeldRepeating == true;
    public bool IsDownRepeating(InputAction action, double repeatsPerSecond) =>
        Button(action)?.IsDownRepeating(repeatsPerSecond) == true;
    public bool AnyDigitalDown() => _attack.IsDown || _dash.IsDown || _interact.IsDown ||
        _grab.IsDown || _hammer.IsDown || _cancelWork.IsDown;
    public void Consume(InputAction action) => Button(action)?.Consume();
    public void ConsumeAll()
    {
        _attack.Consume(); _dash.Consume(); _interact.Consume(); _grab.Consume();
        _hammer.Consume(); _cancelWork.Consume();
    }
    public void Initialize(InputContext context) => Clear();
    public void SetContext(InputContext context) => Clear();
    public void ActivateLayer(InputLayer layer, bool flush = true) { if (flush && layer != InputLayer.UiInteractionOverlay) Clear(); }
    public void DeactivateLayer(InputLayer layer, bool flush = true) { if (flush && layer != InputLayer.UiInteractionOverlay) Clear(); }
    public bool IsLayerConflictHeld(InputLayer layer) => false;
    public bool IsActionBound(InputAction action, InputLayer? layer, InputContext context) =>
        layer == InputLayer.ActionInProgressOverlay
            ? action is InputAction.ActionInProgressOverlay_Interact or InputAction.ActionInProgressOverlay_Cancel
            : layer == null && action is InputAction.Move or InputAction.AimStickPad or InputAction.Attack or
                InputAction.Dash or InputAction.Interact or InputAction.GrabPlace;
    public Vector2 GetAbsoluteMouse(InputAction action) => Vector2.Zero;
    public InputActionSprite? GetInputActionSprite(InputAction action, bool animate, bool held) => null;
    public void CreateImGui() { }
    public void Shutdown() => Dispose();
}
