using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;

[BepInPlugin("local.hotbarmags", "HotbarMags", "1.2.1")]
public class Plugin : BasePlugin
{
    internal static ManualLogSource Logger;

    public override void Load()
    {
        Logger = Log;
        new Harmony("local.hotbarmags").PatchAll();
        AddComponent<Hud>();
        BepInEx.Logging.Logger.Listeners.Add(new InventoryLoadListener());
        Log.LogInfo("HotbarMags loaded");
    }
}

// Lets ammo be placed in a quick slot
[HarmonyPatch(typeof(InventoryController), nameof(InventoryController.IsAtBindablePlace))]
static class AllowAmmoBinding
{
    static void Postfix(Item item, ref bool __result)
    {
        if (item != null && item.TryCast<Ammo>() != null) __result = true;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.SetQuickSlotItem))]
static class QuickSlotPressed
{
    // which ammo type each quick slot was last used for
    static readonly Dictionary<EBoundItem, string> SlotAmmo = new();

    // the keyboard or mouse key seen for each of those slots
    static readonly Dictionary<EBoundItem, UnityEngine.KeyCode> SlotKeys = new();
    static float _lastPress;

    static bool Prefix(Player __instance, EBoundItem quickSlot)
    {
        if (!__instance.IsYourPlayer) return true;
        return !Press(__instance, quickSlot); // false skips the game's own action
    }

    // returns true if this slot is one of ours
    static bool Press(Player player, EBoundItem quickSlot)
    {
        var controller = player.InventoryController;
        var item = controller.Inventory.FastAccess.GetBoundItem(quickSlot);
        var ammo = item?.TryCast<Ammo>();

        if (item != null && ammo == null) // something else is bound here now
        {
            SlotAmmo.Remove(quickSlot);
            SlotKeys.Remove(quickSlot);
            return false;
        }

        if (ammo != null) SlotAmmo[quickSlot] = ammo.TemplateId.ToString();
        if (!SlotAmmo.TryGetValue(quickSlot, out var type)) return false;
        RememberKey(quickSlot);

        // one key press can reach us twice, so ignore the repeat
        if (UnityEngine.Time.time - _lastPress < 0.4f) return true;
        _lastPress = UnityEngine.Time.time;

        // the bound stack is gone or used up, so take another of the same type
        if (ammo == null || !Loader.IsLoose(ammo))
            ammo = Loader.FindStack(controller, type, null);

        Plugin.Logger.LogInfo($"Slot {quickSlot}: bound={item != null}, stack found={ammo != null}");
        Loader.Toggle(controller, ammo);
        return true;
    }

    static UnityEngine.KeyCode _lastKey;
    static float _lastKeyTime = -10f;

    static void CaptureKey()
    {
        if (!UnityEngine.Input.anyKeyDown) return;
        foreach (UnityEngine.KeyCode key in Enum.GetValues(typeof(UnityEngine.KeyCode)))
        {
            // skip "no key" and the keys used for moving, aiming and firing
            if (key is UnityEngine.KeyCode.None or UnityEngine.KeyCode.Mouse0 or UnityEngine.KeyCode.Mouse1
                or UnityEngine.KeyCode.W or UnityEngine.KeyCode.A or UnityEngine.KeyCode.S
                or UnityEngine.KeyCode.D or UnityEngine.KeyCode.LeftShift or UnityEngine.KeyCode.Space
                or UnityEngine.KeyCode.LeftControl or UnityEngine.KeyCode.LeftAlt) continue;
            if (!UnityEngine.Input.GetKeyDown(key)) continue;
            _lastKey = key;
            _lastKeyTime = UnityEngine.Time.time;
            return;
        }
    }

    static void RememberKey(EBoundItem quickSlot)
    {
        CaptureKey();
        if (UnityEngine.Time.time - _lastKeyTime > 1f) return;
        if (SlotKeys.TryGetValue(quickSlot, out var known) && known == _lastKey) return;
        SlotKeys[quickSlot] = _lastKey;
        Plugin.Logger.LogInfo($"Slot {quickSlot} uses key {_lastKey}");
    }

    // the game may ignore the key once a slot is empty, so watch for it here
    public static void CheckKeys(Player player)
    {
        CaptureKey();
        if (UnityEngine.Cursor.visible) return; // inventory or menu is open

        foreach (var pair in new List<KeyValuePair<EBoundItem, UnityEngine.KeyCode>>(SlotKeys))
        {
            if (!UnityEngine.Input.GetKeyDown(pair.Value)) continue;
            if (player.InventoryController.Inventory.FastAccess.GetBoundItem(pair.Key) == null)
                Press(player, pair.Key);
        }
    }
}

static class Loader
{
    static readonly Queue<Magazine> Mags = new();
    static InventoryController _controller;
    static Ammo _ammo;
    static Magazine _mag;
    static float _nextRound;
    static int _expectedMag, _expectedStack;
    public static bool InventoryLoadSeen;

    // in Fika co-op a round only lands once the host has confirmed it
    static bool _waiting, _switchStack;
    static float _giveUpAt;
    const float ConfirmTimeout = 5f;

    // what the mag and stack should hold if only this mod is touching them
    static void Remember()
    {
        _expectedMag = _mag.Count;
        _expectedStack = _ammo.StackObjectsCount;
    }

    const float SecondsPerRound = 0.42f;
    const float MagSwapSeconds = 1.5f;

    public static bool Swapping;
    public static float LastRoundTime = -10f;

    public enum State { Loading, Done, Stopped, NoMag, NoAmmo }

    public static State Current;
    public static int Count, Max, MagsLeft;
    public static float HideAt; // used once loading is over

    public static bool Busy => _controller != null;
    public static bool Owns(ItemController controller) => Busy && _controller.Pointer == controller.Pointer;

    static void Track(Magazine mag)
    {
        Count = mag.Count;
        Max = mag.MaxCount;
        MagsLeft = Mags.Count;
    }

    static void Finish(State state)
    {
        Current = state;
        HideAt = UnityEngine.Time.time + 1.8f;
    }

    static EFT.UI.GUISounds _sounds;

    static void PlayLoadSound()
    {
        try
        {
            if (_sounds == null) _sounds = UnityEngine.Object.FindObjectOfType<EFT.UI.GUISounds>();
            if (_sounds != null) _sounds.PlayUILoadSound();
        }
        catch (Exception e) // a sound problem shouldn't stop the loading
        {
            Plugin.Logger.LogWarning("Load sound failed: " + e.Message);
        }
    }

    // loose means not already sitting in a mag or a gun
    public static bool IsLoose(Ammo ammo)
    {
        try
        {
            var holder = ammo.Parent?.Container?.ParentItem;
            return holder != null && holder.TryCast<Magazine>() == null && holder.TryCast<Weapon>() == null;
        }
        catch (Exception)
        {
            // a used up stack has no parent, and the game throws when asked for it
            return false;
        }
    }

    public static Ammo FindStack(InventoryController controller, string type, string skipId)
    {
        var found = new Il2CppSystem.Collections.Generic.List<Item>();
        controller.GetReachableItemsOfTypeNonAlloc(
            found.Cast<Il2CppSystem.Collections.Generic.IList<Item>>(),
            Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<Item>>(
                new Predicate<Item>(i => i.TryCast<Ammo>() != null)));

        for (var i = 0; i < found.Count; i++)
        {
            var ammo = found[i].TryCast<Ammo>();
            if (ammo != null && ammo.Id.ToString() != skipId &&
                ammo.TemplateId.ToString() == type && IsLoose(ammo))
                return ammo;
        }
        return null;
    }

    static void PlaySwapSound()
    {
        try
        {
            if (_sounds == null) _sounds = UnityEngine.Object.FindObjectOfType<EFT.UI.GUISounds>();
            if (_sounds != null) _sounds.PlayUIUnloadSound();
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning("Swap sound failed: " + e.Message);
        }
    }

    public static void Toggle(InventoryController controller, Ammo ammo)
    {
        if (Busy) // press again to stop
        {
            Stop(true);
            return;
        }

        if (ammo == null) { Finish(State.NoAmmo); return; }

        var found = new Il2CppSystem.Collections.Generic.List<Item>();
        controller.GetReachableItemsOfTypeNonAlloc(
            found.Cast<Il2CppSystem.Collections.Generic.IList<Item>>(),
            Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Predicate<Item>>(
                new Predicate<Item>(i => i.TryCast<Magazine>() != null)));

        for (var i = 0; i < found.Count; i++)
        {
            var mag = found[i].TryCast<Magazine>();
            if (mag != null && mag.Count < mag.MaxCount && mag.CheckCompatibility(ammo))
                Mags.Enqueue(mag);
        }

        Plugin.Logger.LogInfo($"Mags to load: {Mags.Count}");
        if (Mags.Count == 0) { Finish(State.NoMag); return; }
        controller.StopProcesses(); // cancels a load started from the inventory
        Current = State.Loading;
        Track(Mags.Peek());
        MagsLeft = Mags.Count - 1;
        InventoryLoadSeen = false;
        _controller = controller;
        _ammo = ammo;
        _nextRound = UnityEngine.Time.time + SecondsPerRound;
    }

    public static void Tick()
    {
        if (!Busy) return;

        // aiming, firing or sprinting stops loading (cursor is hidden outside the inventory)
        var aimOrFire = UnityEngine.Input.GetMouseButtonDown(1) || UnityEngine.Input.GetMouseButtonDown(0);
        var sprint = UnityEngine.Input.GetKey(UnityEngine.KeyCode.LeftShift) &&
                     UnityEngine.Input.GetKey(UnityEngine.KeyCode.W);
        if (!UnityEngine.Cursor.visible && (aimOrFire || sprint))
        {
            Stop(true);
            return;
        }

        // checked every frame, so an inventory load stops this one straight away
        if (InventoryLoadSeen)
        {
            Plugin.Logger.LogInfo("Stopped: an inventory load started");
            Stop(true);
            return;
        }

        if (_waiting)
        {
            if (_mag.Count == _expectedMag) // our round has landed
            {
                _waiting = false;
                LastRoundTime = UnityEngine.Time.time;
                PlayLoadSound();
                Track(_mag);
                if (_switchStack)
                {
                    _ammo = FindStack(_controller, _ammo.TemplateId.ToString(), _ammo.Id.ToString());
                    if (_ammo == null) { Stop(); return; }
                }
                Remember();
            }
            else if (_mag.Count != _expectedMag - 1 || UnityEngine.Time.time > _giveUpAt)
            {
                Plugin.Logger.LogWarning($"Stopped: round not confirmed, mag shows {_mag.Count}, expected {_expectedMag}");
                Stop(true);
            }
            return;
        }

        if (_mag != null && (_mag.Count != _expectedMag || _ammo.StackObjectsCount != _expectedStack))
        {
            Plugin.Logger.LogInfo("Stopped: something else changed the mag or stack");
            Stop(true);
            return;
        }

        if (UnityEngine.Time.time < _nextRound) return;

        // move on to the next mag once this one is full
        if (_mag == null || _mag.Count >= _mag.MaxCount)
        {
            if (Mags.Count == 0) { Stop(); return; }
            Swapping = _mag != null; // true from the second mag on
            _mag = Mags.Dequeue();
            Track(_mag);
            Remember();
            if (Swapping) PlaySwapSound();
            _nextRound = UnityEngine.Time.time + (Swapping ? MagSwapSeconds : SecondsPerRound);
            return;
        }

        Swapping = false;
        var lastRound = _ammo.StackObjectsCount <= 1;
        var move = _mag.Apply(_controller, _ammo, 1, true);
        if (move.Failed)
        {
            Plugin.Logger.LogWarning("Could not load a round: " + move.Error?.ToString());
            Stop(true);
            return;
        }

        _expectedMag = _mag.Count + 1;
        _switchStack = lastRound;
        _waiting = true;
        _giveUpAt = UnityEngine.Time.time + ConfirmTimeout;
        _nextRound = UnityEngine.Time.time + SecondsPerRound;
        _controller.TryRunNetworkTransaction(move, null);
    }

    public static void Stop(bool early = false)
    {
        if (Busy) Finish(early ? State.Stopped : State.Done);
        Mags.Clear();
        _controller = null;
        _ammo = null;
        _mag = null;
        _waiting = false;
        Swapping = false;
    }
}

[HarmonyPatch(typeof(Player), nameof(Player.LateUpdate))]
static class DriveLoader
{
    static void Postfix(Player __instance)
    {
        if (!__instance.IsYourPlayer) return;
        HandsMotion.Owner = __instance.ProceduralWeaponAnimation;
        try
        {
            QuickSlotPressed.CheckKeys(__instance);
            Loader.Tick();
        }
        catch (Exception e)
        {
            Plugin.Logger.LogError(e);
            Loader.Stop(true);
        }
    }
}

// the game writes "Perform LOAD" to the log when it starts loading a mag itself
public class InventoryLoadListener : ILogListener
{
    public LogLevel LogLevelFilter => LogLevel.All;

    public void LogEvent(object sender, LogEventArgs eventArgs)
    {
        if (eventArgs.Data?.ToString()?.Contains("Perform LOAD") == true)
            Loader.InventoryLoadSeen = true;
    }

    public void Dispose() { }
}

// lowers and tilts the gun while loading, with a small dip for each round
[HarmonyPatch(typeof(EFT.Animations.ProceduralWeaponAnimation), "LateTransformations")]
static class HandsMotion
{
    public static EFT.Animations.ProceduralWeaponAnimation Owner;

    static float _blend;
    static bool _moved;
    static UnityEngine.Vector3 _oldPosition, _newPosition;
    static UnityEngine.Quaternion _oldRotation, _newRotation;

    // undo last frame's offset if the game hasn't already overwritten it
    static void Prefix(EFT.Animations.ProceduralWeaponAnimation __instance)
    {
        if (!_moved || Owner == null || __instance.Pointer != Owner.Pointer) return;
        _moved = false;
        var root = __instance.HandsContainer?.WeaponRootAnim;
        if (root == null) return;
        if (root.position == _newPosition) root.position = _oldPosition;
        if (root.rotation == _newRotation) root.rotation = _oldRotation;
    }

    static void Postfix(EFT.Animations.ProceduralWeaponAnimation __instance)
    {
        if (Owner == null || __instance.Pointer != Owner.Pointer) return;

        _blend = UnityEngine.Mathf.MoveTowards(_blend, Loader.Busy ? 1f : 0f, UnityEngine.Time.deltaTime * 3f);
        var root = __instance.HandsContainer?.WeaponRootAnim;
        var camera = UnityEngine.Camera.main;
        if (_blend <= 0f || root == null || camera == null) return;

        var view = camera.transform;
        var t = UnityEngine.Mathf.SmoothStep(0f, 1f, _blend);
        var bump = UnityEngine.Mathf.Clamp01(1f - (UnityEngine.Time.time - Loader.LastRoundTime) / 0.18f);

        _oldPosition = root.position;
        _oldRotation = root.rotation;

        // change these numbers to move the hands more or less
        root.position = _oldPosition - view.up * (0.14f * t + 0.015f * bump)
                        - view.right * (0.04f * t) - view.forward * (0.04f * t);
        root.rotation = UnityEngine.Quaternion.AngleAxis(28f * t + 3f * bump, view.right) *
                        UnityEngine.Quaternion.AngleAxis(18f * t, view.forward) * _oldRotation;

        _newPosition = root.position;
        _newRotation = root.rotation;
        _moved = true;
    }
}

// see-through white and grey loading ring near the bottom of the screen
public class Hud : UnityEngine.MonoBehaviour
{
    public Hud(IntPtr ptr) : base(ptr) { }

    static readonly UnityEngine.Color Glass = new(0.12f, 0.12f, 0.13f, 0.42f);
    static readonly UnityEngine.Color Rail = new(0.75f, 0.75f, 0.77f, 0.25f);
    static readonly UnityEngine.Color White = new(0.97f, 0.97f, 0.97f, 0.92f);
    static readonly UnityEngine.Color Grey = new(0.68f, 0.68f, 0.70f, 0.90f);

    UnityEngine.Texture2D _disc, _rail;
    UnityEngine.GUIStyle _text;
    float _fill, _alpha;

    void OnGUI()
    {
        if (UnityEngine.Event.current.type != UnityEngine.EventType.Repaint) return;

        var visible = Loader.Busy || UnityEngine.Time.time < Loader.HideAt;
        _alpha = UnityEngine.Mathf.MoveTowards(_alpha, visible ? 1f : 0f, UnityEngine.Time.deltaTime * 5f);
        if (_alpha <= 0f) { _fill = 0f; return; }

        // ring is 88 wide at its middle and 6 thick, so 94 across outside and 82 inside
        if (_disc == null) _disc = MakeCircle(128, 0f);
        if (_rail == null) _rail = MakeCircle(188, 82f / 94f);
        if (_text == null)
        {
            _text = new UnityEngine.GUIStyle(UnityEngine.GUI.skin.label);
            _text.alignment = UnityEngine.TextAnchor.MiddleCenter;
            _text.normal.textColor = UnityEngine.Color.white;
        }

        var state = Loader.Current;
        var empty = state == Loader.State.NoMag || state == Loader.State.NoAmmo;
        var target = empty || Loader.Max == 0 ? 0f : (float)Loader.Count / Loader.Max;
        // a lower target means a new mag, so restart the ring
        _fill = target < _fill ? target
            : UnityEngine.Mathf.MoveTowards(_fill, target, UnityEngine.Time.deltaTime * 0.8f);

        var tone = state == Loader.State.Loading || state == Loader.State.Done ? White : Grey;
        var u = UnityEngine.Screen.height / 1080f * 0.8f;
        var x = UnityEngine.Screen.width / 2f;
        var y = UnityEngine.Screen.height * 0.76f;

        Circle(_disc, x, y, 108f * u, Glass);
        Circle(_rail, x, y, 94f * u, Rail);
        const int steps = 200;
        for (var i = 0; i < _fill * steps; i++)
        {
            var angle = i * UnityEngine.Mathf.PI * 2f / steps;
            Circle(_disc, x + UnityEngine.Mathf.Sin(angle) * 44f * u,
                y - UnityEngine.Mathf.Cos(angle) * 44f * u, 6f * u, tone);
        }

        if (empty)
        {
            Text("!", x, y, 34f * u, Grey);
        }
        else
        {
            Text($"{Loader.Count}", x, y - 7f * u, 32f * u, White);
            Text($"/ {Loader.Max}", x, y + 19f * u, 15f * u, Grey);
        }

        var caption = state == Loader.State.NoAmmo ? "Out of this ammo"
            : state == Loader.State.NoMag ? "No mag to load"
            : state == Loader.State.Done ? "Loaded"
            : state == Loader.State.Stopped ? "Stopped"
            : Loader.Swapping ? "Next magazine" : "Loading";
        Text(caption, x, y + 74f * u, 19f * u, tone);

        if (state == Loader.State.Loading && Loader.MagsLeft > 0)
            Text($"{Loader.MagsLeft} more queued", x, y + 97f * u, 14f * u, Grey);

        UnityEngine.GUI.color = UnityEngine.Color.white;
    }

    void Circle(UnityEngine.Texture2D texture, float x, float y, float size, UnityEngine.Color color)
    {
        color.a *= _alpha;
        UnityEngine.GUI.color = color;
        UnityEngine.GUI.DrawTexture(new UnityEngine.Rect(x - size / 2f, y - size / 2f, size, size), texture);
    }

    void Text(string text, float x, float y, float size, UnityEngine.Color color)
    {
        _text.fontSize = UnityEngine.Mathf.RoundToInt(size);
        var area = new UnityEngine.Rect(x - 200f, y - size, 400f, size * 2f);

        // soft shadow keeps white text readable on snow and sky
        UnityEngine.GUI.color = new UnityEngine.Color(0f, 0f, 0f, 0.6f * _alpha);
        UnityEngine.GUI.Label(new UnityEngine.Rect(area.x + 1f, area.y + 1f, area.width, area.height), text, _text);
        color.a *= _alpha;
        UnityEngine.GUI.color = color;
        UnityEngine.GUI.Label(area, text, _text);
    }

    // a smooth white circle; inner above 0 cuts out the middle to make a ring
    static UnityEngine.Texture2D MakeCircle(int size, float inner)
    {
        var texture = new UnityEngine.Texture2D(size, size, UnityEngine.TextureFormat.RGBA32, false);
        texture.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
        var mid = (size - 1) / 2f;
        var hole = inner * size / 2f;
        for (var px = 0; px < size; px++)
        for (var py = 0; py < size; py++)
        {
            var distance = UnityEngine.Mathf.Sqrt((px - mid) * (px - mid) + (py - mid) * (py - mid));
            var alpha = UnityEngine.Mathf.Clamp01(size / 2f - distance);
            if (inner > 0f) alpha *= UnityEngine.Mathf.Clamp01(distance - hole);
            texture.SetPixel(px, py, new UnityEngine.Color(1f, 1f, 1f, alpha));
        }
        texture.Apply();
        return texture;
    }
}
