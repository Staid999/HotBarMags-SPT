using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;

[BepInPlugin("local.hotbarmags", "HotbarMags", "0.1.0")]
public class Plugin : BasePlugin
{
    internal static ManualLogSource Logger;

    public override void Load()
    {
        Logger = Log;
        new Harmony("local.hotbarmags").PatchAll();
        AddComponent<Hud>();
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

        if (UnityEngine.Time.time < _nextRound) return;

        // move on to the next mag once this one is full
        if (_mag == null || _mag.Count >= _mag.MaxCount)
        {
            if (Mags.Count == 0) { Stop(); return; }
            Swapping = _mag != null; // true from the second mag on
            _mag = Mags.Dequeue();
            Track(_mag);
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

        _controller.TryRunNetworkTransaction(move, null);
        PlayLoadSound();
        LastRoundTime = UnityEngine.Time.time;
        Track(_mag);
        _nextRound = UnityEngine.Time.time + SecondsPerRound;
        if (lastRound)
        {
            _ammo = FindStack(_controller, _ammo.TemplateId.ToString(), _ammo.Id.ToString());
            if (_ammo == null) Stop();
        }
    }

    public static void Stop(bool early = false)
    {
        if (Busy) Finish(early ? State.Stopped : State.Done);
        Mags.Clear();
        _controller = null;
        _ammo = null;
        _mag = null;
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

// starting a load from the inventory cancels the hotbar load
[HarmonyPatch]
static class InventoryLoadStarted
{
    static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var method in typeof(ItemController).GetMethods())
            if (method.Name == "LoadMagazine") yield return method;
    }

    static void Prefix(ItemController __instance)
    {
        if (Loader.Owns(__instance)) Loader.Stop(true); // bots' loading is ignored
    }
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

// loading ring and round counter near the bottom of the screen
public class Hud : UnityEngine.MonoBehaviour
{
    public Hud(IntPtr ptr) : base(ptr) { }

    static readonly UnityEngine.Color Brass = new(0.86f, 0.68f, 0.32f);
    static readonly UnityEngine.Color Bone = new(0.91f, 0.89f, 0.82f);
    static readonly UnityEngine.Color Green = new(0.55f, 0.76f, 0.40f);
    static readonly UnityEngine.Color Red = new(0.82f, 0.36f, 0.28f);
    static readonly UnityEngine.Color Track = new(0.22f, 0.23f, 0.20f);
    static readonly UnityEngine.Color Backing = new(0.05f, 0.06f, 0.05f, 0.78f);

    UnityEngine.Texture2D _dot;
    UnityEngine.GUIStyle _text;
    float _fill, _alpha;

    void OnGUI()
    {
        if (UnityEngine.Event.current.type != UnityEngine.EventType.Repaint) return;

        var visible = Loader.Busy || UnityEngine.Time.time < Loader.HideAt;
        _alpha = UnityEngine.Mathf.MoveTowards(_alpha, visible ? 1f : 0f, UnityEngine.Time.deltaTime * 5f);
        if (_alpha <= 0f) { _fill = 0f; return; }

        if (_dot == null) _dot = MakeDot(64);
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

        var accent = state == Loader.State.Done ? Green
            : state == Loader.State.Loading ? Brass : Red;

        var u = UnityEngine.Screen.height / 1080f * 0.78f; // scales with resolution
        var x = UnityEngine.Screen.width / 2f;
        var y = UnityEngine.Screen.height * 0.74f;

        Dot(x, y, 112f * u, Backing);
        const int steps = 180;
        for (var i = 0; i < steps; i++)
        {
            var angle = i * UnityEngine.Mathf.PI * 2f / steps;
            var filled = i < _fill * steps;
            Dot(x + UnityEngine.Mathf.Sin(angle) * 44f * u,
                y - UnityEngine.Mathf.Cos(angle) * 44f * u,
                9f * u, filled ? accent : Track);
        }

        if (empty)
        {
            Text("!", x, y, 40f * u, accent, true);
            Text(state == Loader.State.NoAmmo ? "Out of this ammo" : "No mag to load", x, y + 82f * u, 22f * u, Bone, true);
        }
        else
        {
            Text($"{UnityEngine.Mathf.RoundToInt(_fill * 100f)}%", x, y, 22f * u, Bone, false);
            Text($"{Loader.Count} / {Loader.Max}", x, y + 82f * u, 36f * u, Bone, true);

            var caption = state == Loader.State.Done ? "Loading complete"
                : state == Loader.State.Stopped ? "Loading stopped"
                : Loader.Swapping ? "Swapping magazine"
                : "Loading magazine";
            Text(caption, x, y + 114f * u, 18f * u, accent, false);

            if (state == Loader.State.Loading)
            {
                var more = Loader.MagsLeft > 0 ? $"{Loader.MagsLeft} more in line. " : "";
                Text(more + "Aim, fire or sprint to stop", x, y + 138f * u, 14f * u, Bone, false);
            }
        }

        UnityEngine.GUI.color = UnityEngine.Color.white;
    }

    void Dot(float x, float y, float size, UnityEngine.Color color)
    {
        color.a *= _alpha;
        UnityEngine.GUI.color = color;
        UnityEngine.GUI.DrawTexture(new UnityEngine.Rect(x - size / 2f, y - size / 2f, size, size), _dot);
    }

    void Text(string text, float x, float y, float size, UnityEngine.Color color, bool bold)
    {
        _text.fontSize = UnityEngine.Mathf.RoundToInt(size);
        _text.fontStyle = bold ? UnityEngine.FontStyle.Bold : UnityEngine.FontStyle.Normal;
        var area = new UnityEngine.Rect(x - 250f, y - size, 500f, size * 2f);

        // drop shadow keeps it readable on snow and sky
        UnityEngine.GUI.color = new UnityEngine.Color(0f, 0f, 0f, 0.85f * _alpha);
        UnityEngine.GUI.Label(new UnityEngine.Rect(area.x + 2f, area.y + 2f, area.width, area.height), text, _text);
        color.a *= _alpha;
        UnityEngine.GUI.color = color;
        UnityEngine.GUI.Label(area, text, _text);
    }

    // a smooth white circle, tinted when drawn
    static UnityEngine.Texture2D MakeDot(int size)
    {
        var texture = new UnityEngine.Texture2D(size, size, UnityEngine.TextureFormat.RGBA32, false);
        texture.hideFlags = UnityEngine.HideFlags.HideAndDontSave;
        var mid = (size - 1) / 2f;
        for (var px = 0; px < size; px++)
        for (var py = 0; py < size; py++)
        {
            var distance = UnityEngine.Mathf.Sqrt((px - mid) * (px - mid) + (py - mid) * (py - mid));
            var alpha = UnityEngine.Mathf.Clamp01(size / 2f - distance);
            texture.SetPixel(px, py, new UnityEngine.Color(1f, 1f, 1f, alpha));
        }
        texture.Apply();
        return texture;
    }
}
