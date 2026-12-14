using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace VoiceCore.Ui;

/// <summary>
/// 屏幕上方的大字提示：下游 mod 借它给玩家反馈（"咔咔！仪式 +3"这类）。
/// 独立 CanvasLayer，Label 直接挂在层上、不参与任何布局，所以不会跟别的界面抢位置。
/// </summary>
internal sealed partial class Toast : CanvasLayer
{
    private const int MaxStack = 4;

    private static Toast? _instance;
    private static Font? _font;

    private readonly List<Label> _live = new();

    public Toast()
    {
        Layer = 97;
        Name = "VoiceCoreToast";
    }

    public static void Show(string? text, float seconds, ToastColor color)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return;

        if (_instance == null || !GodotObject.IsInstanceValid(_instance))
        {
            _instance = new Toast();
            tree.Root.AddChild(_instance);
        }

        _instance.Spawn(text!, Mathf.Max(0.8f, seconds), ToColor(color));
    }

    private static Color ToColor(ToastColor color) => color switch
    {
        ToastColor.Cream => new Color(1f, 0.964706f, 0.886275f),
        ToastColor.SkyBlue => new Color(0.529412f, 0.807843f, 0.921569f),
        ToastColor.Red => new Color(0.93f, 0.33f, 0.28f),
        _ => new Color(0.937255f, 0.784314f, 0.317647f)
    };

    private void Spawn(string text, float seconds, Color color)
    {
        var tree = Engine.GetMainLoop() as SceneTree;
        if (tree == null) return;

        var size = tree.Root.GetViewport().GetVisibleRect().Size;
        if (size.X < 64f || size.Y < 64f) size = new Vector2(1920f, 1080f);

        _live.RemoveAll(l => !GodotObject.IsInstanceValid(l));
        var slot = Math.Min(_live.Count, MaxStack - 1);

        var px = (int)Mathf.Clamp(size.Y / 24f, 18f, 56f);
        var top = 0.16f + 0.055f * slot;

        var label = new Label
        {
            Text = text,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = top,
            AnchorBottom = top,
            OffsetTop = -40f,
            OffsetBottom = 40f,
            GrowHorizontal = Control.GrowDirection.Both
        };

        var font = BannerFont();
        if (font != null) label.AddThemeFontOverride("font", font);
        label.AddThemeFontSizeOverride("font_size", px);
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.55f));
        label.AddThemeConstantOverride("outline_size", Mathf.Max(5, px / 4));

        label.PivotOffset = new Vector2(size.X * 0.5f, 40f);
        label.Modulate = Colors.Transparent;
        label.Scale = Vector2.One * 1.35f;

        AddChild(label);
        _live.Add(label);

        var tween = CreateTween();
        tween.SetParallel(true);
        tween.TweenProperty(label, "modulate:a", 1.0f, 0.18f);
        tween.TweenProperty(label, "scale", Vector2.One, 0.32f)
            .SetTrans(Tween.TransitionType.Expo)
            .SetEase(Tween.EaseType.Out);
        tween.Chain().TweenInterval(seconds);
        tween.Chain().TweenProperty(label, "modulate:a", 0.0f, 0.4f);
        tween.Chain().TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(label)) label.QueueFree();
        }));
    }

    /// <summary>粗体字：优先当前语言的替身字体，没有就用简体中文的（文案全是中文），再退原版标题字体。</summary>
    internal static Font? BannerFont()
    {
        if (_font != null && GodotObject.IsInstanceValid(_font)) return _font;

        try
        {
            var lang = LocManager.Instance?.Language;
            if (!string.IsNullOrEmpty(lang) && FontManager.NeedsFontSubstitution(lang))
            {
                _font = FontManager.GetSubstituteFont(lang, FontType.Bold);
                if (_font != null) return _font;
            }
        }
        catch (Exception e)
        {
            Log.Info($"取替身字体失败（{e.GetType().Name}），换中文兜底");
        }

        try
        {
            _font = FontManager.GetSubstituteFont("zhs", FontType.Bold);
            if (_font != null) return _font;
        }
        catch (Exception e)
        {
            Log.Info($"取中文字体失败：{e.Message}");
        }

        try
        {
            _font = ResourceLoader.Load<Font>("res://themes/spectral_bold_shared.tres");
        }
        catch (Exception e)
        {
            Log.Info($"取原版标题字体失败：{e.Message}");
        }

        return _font;
    }
}
