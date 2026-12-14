using Godot;

namespace VoiceCore.Ui;

/// <summary>
/// 左下角一行状态字：在听没有、峰值多少、词表几个。默认不显示，Ctrl+Alt+0 随时开关。
/// 排查「念了没反应」时，这一行比翻日志快得多。
/// </summary>
internal sealed partial class StatusHud : CanvasLayer
{
    private Label? _label;

    public StatusHud()
    {
        Layer = 93;
        Name = "VoiceCoreStatus";
    }

    public void Build()
    {
        _label = new Label
        {
            Text = "语音前置启动中…",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 1f,
            AnchorRight = 0f,
            AnchorBottom = 1f,
            OffsetLeft = 12f,
            OffsetTop = -34f,
            OffsetRight = 720f,
            OffsetBottom = -6f
        };

        var font = Toast.BannerFont();
        if (font != null) _label.AddThemeFontOverride("font", font);
        _label.AddThemeFontSizeOverride("font_size", 15);
        _label.AddThemeColorOverride("font_color", new Color(0.72f, 0.88f, 1f, 0.92f));
        _label.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.65f));
        _label.AddThemeConstantOverride("outline_size", 4);

        AddChild(_label);
    }

    public void SetText(string text)
    {
        if (_label != null && GodotObject.IsInstanceValid(_label)) _label.Text = text;
    }
}
