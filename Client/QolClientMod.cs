using System.Diagnostics;
using System.Globalization;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Mods.Qol.Client;

/// <summary>The shortcut chosen on the page (same record in Server/ScoreKey.cs). Key: a Windows virtual-key code, or 0 for
/// Mouse: 1 left, 2 right, 3 middle, 4 and 5 the side buttons.</summary>
public sealed record QolScoreKey(bool On, bool Ctrl, bool Shift, bool Alt, int Key, int Mouse, bool ShowHudButton = true);

/// <summary>The client half of QOL: the shortcut (Ctrl + left click until the server says otherwise) on an item (inventory,
/// worn gear or stash) sends "/score (inventory id) (item id)"; the server half answers with the item's score. The key or
/// the click still reaches the game.</summary>
public sealed class QolClientMod : IClientMod
{
    IClientContext? _ctx;
    QolScoreKey _key = new(true, true, false, false, 0, 1);
    bool _unloading;

    // Native HUD quick button, using the game's own Button. The 140-wide left-hand button keeps its
    // left edge at 328.4, so this one shares its top (1348.6) and height (36) and sits 8 units to
    // the right of its new right edge (468.4).
    const float HudButtonWidth = 124f;
    const float HudButtonHeight = 36f;
    const float HudButtonCentreX = 0.2103f;
    const float HudButtonCentreY = 0.8541f;
    const string HudButtonText = "QOL Mods";
    const string HudButtonTextColour = "rgb( 253, 192, 118 )";
    IUiWindow? _hudWindow;
    IUiControl? _hudFrame;
    IButton? _hudButton;
    ILabel? _hudLabel;
    IDisposable? _hudFileReg;
    string _hudRootId = string.Empty;
    nint _hudNativeHandle;
    int _hudUiSequence;
    float _hudUiRetryDelay;
    float _hudLayoutWidth = -1f;
    float _hudLayoutHeight = -1f;
    bool _hudTopmostWarned;
    GamePanel _hudTopmostPanels = (GamePanel)(-1);
    long _hudClickTicks;
    bool _pointerOverHudButton;
    bool _hudHoverResetPending;
    long _lastHudPointerEventTicks;

    public void Load(IClientContext context)
    {
        _ctx = context;
        _unloading = false;
        context.TrackDisposable(context.Game.Input.OnMouse(OnMouse, priority: 5, allowWhenTextInputFocused: false));
        context.TrackDisposable(context.Game.Input.OnMouse(OnMouseHudButton, priority: 100, allowWhenTextInputFocused: true));
        context.TrackDisposable(context.Game.Input.OnKey(OnKey, priority: 5, allowWhenTextInputFocused: false));
        context.TrackDisposable(context.Net.OnGameThread<QolScoreKey>(key =>
        {
            if (key == _key) return;
            _key = key;
            context.Logger.Info($"qolhub: shortcut is now {key}");
        }));
        context.Game.Frame += OnFrame;
        context.Logger.Info("qolhub: ready, Ctrl + left click on an item shows its score");
    }

    public void Unload()
    {
        _unloading = true;
        CloseHudButton();
        if (_ctx is { } context) context.Game.Frame -= OnFrame;
        _ctx = null;
    }

    void OnFrame(float deltaSeconds)
    {
        if (_unloading || _ctx is not { } context) return;
        if (!_key.ShowHudButton)
        {
            // Destroy instead of only hiding, so a button hidden while hovered cannot keep a stale highlight.
            CloseHudButton();
            return;
        }
        if (_hudUiRetryDelay > 0f) _hudUiRetryDelay -= deltaSeconds;

        if (!context.Game.Screens.IsInGame)
        {
            HideHudButton();
            return;
        }

        IUiControl? hud = null;
        try { hud = context.Game.Screens.GetPanelControl(GamePanel.Hud); } catch { }
        if (hud is null || hud.NativeHandle == 0)
        {
            HideHudButton();
            return;
        }

        if (_hudNativeHandle != 0 && _hudNativeHandle != hud.NativeHandle)
            CloseHudButton();
        _hudNativeHandle = hud.NativeHandle;

        if (_hudHoverResetPending)
        {
            _hudHoverResetPending = false;
            context.Logger.Info("qolhub: HUD button hover reset after pointer leave");
            CloseHudButton();
            _hudNativeHandle = hud.NativeHandle;
        }

        if (_hudFrame is null)
        {
            CloseHudButton();
            _hudNativeHandle = hud.NativeHandle;
            if (_hudUiRetryDelay > 0f) return;
            if (!CreateHudButton(context, hud))
            {
                _hudUiRetryDelay = 2f;
                return;
            }
        }

        UiRect screen = hud.Rect;
        if (_hudLayoutWidth != screen.Width || _hudLayoutHeight != screen.Height)
            LayoutHudButton(screen);

        try
        {
            if (_hudFrame is not null && !_hudFrame.Visible) _hudFrame.Visible = true;
        }
        catch (Exception e)
        {
            context.Logger.Warn($"qolhub: HUD button visibility failed: {e.Message}");
            CloseHudButton();
            _hudUiRetryDelay = 2f;
        }
        // GetChildren() lists our managed frame before the native HUD children regardless of the real
        // z-order, so checking the last child every frame caused an endless remove/append cycle while
        // the pointer was moving. Only raise the button when the set of open HUD panels changes (or
        // after it was rebuilt); otherwise leave its z-order untouched.
        GamePanel activePanels = context.Game.Screens.ActivePanels;
        if (activePanels != _hudTopmostPanels)
        {
            EnsureHudButtonTopmost();
            _hudTopmostPanels = activePanels;
        }
        // Mouse-move events are authoritative while they are arriving. The cursor snapshot can lag
        // behind the latest event; only poll it after the event stream has been quiet for 200 ms.
        if (Stopwatch.GetTimestamp() - _lastHudPointerEventTicks >= Stopwatch.Frequency * 200 / 1000)
        {
            var pointer = context.Game.Input.MousePosition;
            TrackHudButtonPointer(pointer.X, pointer.Y);
        }
    }

    // Panels such as the stash are added to the HUD later and draw above earlier children. Raise the
    // button once when the active panels change; doing this every frame made the native Button lose
    // its matching hover-leave events while the pointer moved between adjacent HUD buttons.
    void EnsureHudButtonTopmost()
    {
        if (_hudFrame is null || !_hudFrame.Visible) return;
        try
        {
            IUiControl frame = _hudFrame;
            IUiControl? parent = frame.Parent;
            if (parent is null) return;
            parent.RemoveChild(frame);
            parent.AddChild(frame, -1);
            _ctx?.Logger.Info("qolhub: HUD button raised after active panels changed");
        }
        catch (Exception e)
        {
            if (!_hudTopmostWarned && _ctx is { } context)
            {
                _hudTopmostWarned = true;
                context.Logger.Warn($"qolhub: HUD button topmost reorder failed: {e.Message}");
            }
        }
    }

    void HideHudButton()
    {
        CloseHudButton();
    }

    void CloseHudButton()
    {
        try { _hudFrame?.Destroy(); } catch { }
        _hudFrame = null;
        _hudWindow = null;
        _hudButton = null;
        _hudLabel = null;
        try { _hudFileReg?.Dispose(); } catch { }
        _hudFileReg = null;
        _hudRootId = string.Empty;
        _hudNativeHandle = 0;
        _hudLayoutWidth = -1f;
        _hudLayoutHeight = -1f;
        _pointerOverHudButton = false;
        _hudHoverResetPending = false;
        _hudTopmostPanels = (GamePanel)(-1);
    }

    bool CreateHudButton(IClientContext context, IUiControl hud)
    {
        try
        {
            int sequence = ++_hudUiSequence;
            string rootId = $"qolhub_hud_root_{sequence}";
            string virtualPath = $"Metadata/UI/Mods/QolHub/QuickOpen_{sequence}.ui";
            _hudFileReg = context.Game.Files.RegisterVirtualTextFile(virtualPath, BuildHudButtonUi(rootId), priority: 60);
            _hudWindow = context.Game.Ui.CreateWindowInto(hud, virtualPath, rootId);
            _hudButton = _hudWindow is { IsOpen: true } ? _hudWindow.Find<IButton>("qolhub_hud_button") : null;
            _hudLabel = _hudWindow is { IsOpen: true } ? _hudWindow.Find<ILabel>("qolhub_hud_label") : null;
            _hudFrame = _hudWindow is { IsOpen: true } ? (_hudWindow.Find<IUiControl>(rootId) ?? _hudWindow as IUiControl) : null;
            if (_hudWindow is null || _hudWindow.NativeHandle == 0 || !_hudWindow.IsOpen || _hudButton is null || _hudLabel is null || _hudFrame is null)
            {
                context.Logger.Warn("qolhub: could not create the native HUD button");
                CloseHudButton();
                return false;
            }
            _hudRootId = rootId;
            _hudLabel.Text = HudButtonText;
            _hudLabel.ForegroundColor = HudButtonTextColour;
            _hudNativeHandle = hud.NativeHandle;
            context.Logger.Info("qolhub: native HUD button created");
            return true;
        }
        catch (Exception e)
        {
            context.Logger.Warn($"qolhub: native HUD button failed: {e.Message}");
            CloseHudButton();
            return false;
        }
    }

    static string BuildHudButtonUi(string rootId)
    {
        string w = HudButtonWidth.ToString(CultureInfo.InvariantCulture);
        string h = HudButtonHeight.ToString(CultureInfo.InvariantCulture);
        return $"""
            // QOL HUD quick button (native game Button, the same primitive as the Shop button)
            <DEFINITIONS>
            begin Frame
                id = {rootId};
                size = {w}, {h};
                visible = true;
                mouse_enabled = true;
                begin Button
                    id = qolhub_hud_button;
                    location = 0, 0;
                    size = {w}, {h};
                    text = "";
                    begin Label
                        id = qolhub_hud_label;
                        location = 0, 0;
                        size = {w}, {h};
                        auto_size = false;
                        text_align = MiddleCentre;
                        font = Fonts.SmallNormalSC;
                        foreground_colour = {HudButtonTextColour};
                        text = "";
                    end
                end
            end
            """;
    }

    void LayoutHudButton(UiRect screen)
    {
        if (_hudFrame is null) return;
        try
        {
            float centreX = screen.X + screen.Width * HudButtonCentreX;
            float centreY = screen.Y + screen.Height * HudButtonCentreY;
            float left = centreX - HudButtonWidth * 0.5f;
            float top = centreY - HudButtonHeight * 0.5f;
            _hudFrame.MoveTo(left, top);
            _hudLayoutWidth = screen.Width;
            _hudLayoutHeight = screen.Height;
        }
        catch (Exception e)
        {
            if (_ctx is { } context)
                context.Logger.Warn($"qolhub: HUD button layout failed: {e.Message}");
        }
    }

    void OnHudButtonClicked()
    {
        if (_unloading || _ctx is not { } context || !context.Game.Screens.IsInGame) return;
        long now = Stopwatch.GetTimestamp();
        if (now - _hudClickTicks < Stopwatch.Frequency / 3) return;
        _hudClickTicks = now;
        context.Logger.Info("qolhub: HUD button clicked");
        context.Game.Chat.SendLine("/qolmod");
    }

    // Native Button hover can stick if its leave event is missed while panels reorder the HUD.
    // Track both mouse moves and the actual cursor; mark a reset and rebuild on the next frame.
    void TrackHudButtonPointer(float x, float y)
    {
        if (_hudFrame is null || !_hudFrame.Visible)
        {
            _pointerOverHudButton = false;
            return;
        }
        bool inside = IsHudButtonPoint(x, y);
        if (_pointerOverHudButton && !inside) _hudHoverResetPending = true;
        _pointerOverHudButton = inside;
    }

    bool IsHudButtonPoint(float x, float y)
    {
        try
        {
            if (_hudFrame is not { Visible: true } frame) return false;
            // Mouse input is in overlay screen pixels; the native Rect is in HUD UI units.
            OverlayState display = _ctx?.Game.Overlay.GetState() ?? OverlayState.Empty;
            if (display.DisplayWidth > 0f && display.DisplayHeight > 0f
                && _hudLayoutWidth > 0f && _hudLayoutHeight > 0f)
            {
                x *= _hudLayoutWidth / display.DisplayWidth;
                y *= _hudLayoutHeight / display.DisplayHeight;
            }
            UiRect rect = _hudButton?.Rect ?? frame.Rect;
            return x >= rect.X && x <= rect.X + rect.Width && y >= rect.Y && y <= rect.Y + rect.Height;
        }
        catch { return false; }
    }

    bool HandleHudButtonClick(float x, float y)
    {
        if (IsHudButtonPoint(x, y))
        {
            OnHudButtonClicked();
            return true;
        }
        return false;
    }

    void OnMouseHudButton(MouseEventArgs e)
    {
        if (_unloading || _ctx is not { } context || !context.Game.Screens.IsInGame) return;
        _lastHudPointerEventTicks = Stopwatch.GetTimestamp();
        if (e.Kind == InputEventKind.Move)
        {
            TrackHudButtonPointer(e.X, e.Y);
            return;
        }
        if (e.Kind is InputEventKind.Down or InputEventKind.Up)
            TrackHudButtonPointer(e.X, e.Y);
        // Do not consume the event: the native UI must still see the matching mouse-down/up to clear
        // its hover/pressed visual state. The click handler is debounced against repeat calls.
        if (e.Kind == InputEventKind.Down && e.Button == MouseButton.Left)
            HandleHudButtonClick(e.X, e.Y);
    }

    void OnMouse(MouseEventArgs e)
    {
        if (e.Kind != InputEventKind.Down || _key.Mouse == 0) return;
        int button = e.Button switch
        {
            MouseButton.Left => 1, MouseButton.Right => 2, MouseButton.Middle => 3, MouseButton.X1 => 4, MouseButton.X2 => 5, _ => 0,
        };
        if (button == _key.Mouse && Held(e.Modifiers)) Score();
    }

    void OnKey(KeyEventArgs e)
    {
        if (e.IsDown && !e.IsRepeat && _key.Key != 0 && e.VirtualKey == _key.Key && Held(e.Modifiers)) Score();
    }

    /// <summary>Exactly the chosen modifiers: "G" does not answer to Ctrl + G.</summary>
    bool Held(KeyModifiers now) =>
        ((now & KeyModifiers.Control) != 0) == _key.Ctrl && ((now & KeyModifiers.Shift) != 0) == _key.Shift && ((now & KeyModifiers.Alt) != 0) == _key.Alt;

    void Score()
    {
        // Stackable items (currency, cards) never have a score.
        if (!_key.On || _ctx is not { } c || c.Game.Hover.RefreshHoveredItem() is not { ItemId: not 0 } item || item.MaxStackSize > 1) return;
        c.Game.Chat.SendLine(string.Create(CultureInfo.InvariantCulture, $"/score {item.InventoryId} {item.ItemId}"));
    }
}
