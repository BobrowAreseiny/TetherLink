using System.Windows.Input;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;

namespace ProxyBridge.Controls;

/// <summary>
/// Кольцо-выключатель, общее для Windows и Android.
///
/// Анимации:
///  • «дыхание» свечения — спокойное в ожидании, сильнее при подключении;
///  • ripple при включении и при потере связи;
///  • орбита точки вокруг кольца, пока идёт проверка/подключение;
///  • мягкая смена текста и лёгкий отскок при смене состояния.
///
/// Компонент ничего не знает о платформах и не лезет в сервисы: только вид и анимации.
/// </summary>
public sealed class PbPowerRing : ContentView
{
    private const double RingSize = 270;
    private const double CoreSize = 190;

    private const uint PulseRate = 33;   // 30 fps достаточно для медленного дыхания
    private const uint OrbitRate = 24;

    private static readonly Color Accent = Color.FromArgb("#5FB3D4");
    private static readonly Color Warn = Color.FromArgb("#C9A65F");
    private static readonly Color Idle = Color.FromArgb("#7E8B96");
    private static readonly Color Muted = Color.FromArgb("#7E8B96");
    private static readonly Color StrokeIdle = Color.FromArgb("#232B33");
    private static readonly Color Surface = Color.FromArgb("#12161A");
    private static readonly Color Track = Color.FromArgb("#1A2027");
    private static readonly Color GlowOn = Color.FromArgb("#3ED598");
    private static readonly Color GlowBusy = Color.FromArgb("#C9A65F");
    private static readonly Color GlowIdle = Color.FromArgb("#3E7FA6");

    private readonly Grid _root;
    private readonly Border _halo;
    private readonly Border _pulse;
    private readonly Border _track;
    private readonly Grid _orbit;
    private readonly Border _orbitDot;
    private readonly Border _ring;
    private readonly Label _title;
    private readonly Label _subtitle;

    private bool _loaded;
    private bool _orbitRunning;
    private RingState _state = RingState.Off;

    private enum RingState
    {
        Off,
        Busy,
        On,
        Warning,
    }

    public PbPowerRing()
    {
        _halo = MakeGlow();
        _pulse = MakeGlow();
        _pulse.Opacity = 0;

        _track = new Border
        {
            WidthRequest = RingSize,
            HeightRequest = RingSize,
            Stroke = new SolidColorBrush(Track),
            StrokeThickness = 1,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(RingSize / 2) },
            InputTransparent = true,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };

        _orbitDot = new Border
        {
            WidthRequest = 8,
            HeightRequest = 8,
            BackgroundColor = Warn,
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(4) },
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Start,
            Margin = new Thickness(0, 8, 0, 0),
            InputTransparent = true,
        };

        _orbit = new Grid
        {
            WidthRequest = RingSize,
            HeightRequest = RingSize,
            Opacity = 0,
            InputTransparent = true,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Children = { _orbitDot },
        };

        _title = new Label
        {
            FontSize = 18,
            FontAttributes = FontAttributes.Bold,
            HorizontalTextAlignment = TextAlignment.Center,
            TextColor = Idle,
            Text = Title,
        };

        _subtitle = new Label
        {
            FontSize = 11,
            TextColor = Muted,
            HorizontalTextAlignment = TextAlignment.Center,
            LineBreakMode = LineBreakMode.WordWrap,
            MaxLines = 2,
            MaximumWidthRequest = CoreSize - 20,
            Margin = new Thickness(8, 0),
            Text = Subtitle,
        };

        _ring = new Border
        {
            WidthRequest = CoreSize,
            HeightRequest = CoreSize,
            BackgroundColor = Surface,
            Stroke = new SolidColorBrush(StrokeIdle),
            StrokeThickness = 2,
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(CoreSize / 2) },
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Content = new VerticalStackLayout
            {
                Spacing = 2,
                HorizontalOptions = LayoutOptions.Center,
                VerticalOptions = LayoutOptions.Center,
                Children = { _title, _subtitle },
            },
        };
        SemanticProperties.SetHint(_ring, "Нажмите для включения или отключения прокси-сервера.");

        var tap = new TapGestureRecognizer();
        tap.Tapped += OnTapped;
        _ring.GestureRecognizers.Add(tap);

        _root = new Grid
        {
            WidthRequest = RingSize,
            HeightRequest = RingSize,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Children = { _halo, _pulse, _track, _orbit, _ring },
        };

        Content = _root;
        WidthRequest = RingSize;
        HeightRequest = RingSize;
        HorizontalOptions = LayoutOptions.Center;
        VerticalOptions = LayoutOptions.Center;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        ApplyState(animate: false);
    }

    // ---- Bindable properties ----

    public static readonly BindableProperty IsOnProperty = BindableProperty.Create(
        nameof(IsOn), typeof(bool), typeof(PbPowerRing), false,
        propertyChanged: (b, _, _) => ((PbPowerRing)b).ApplyState(animate: true));

    public static readonly BindableProperty IsBusyProperty = BindableProperty.Create(
        nameof(IsBusy), typeof(bool), typeof(PbPowerRing), false,
        propertyChanged: (b, _, _) => ((PbPowerRing)b).ApplyState(animate: true));

    public static readonly BindableProperty IsWarningProperty = BindableProperty.Create(
        nameof(IsWarning), typeof(bool), typeof(PbPowerRing), false,
        propertyChanged: (b, _, _) => ((PbPowerRing)b).ApplyState(animate: true));

    public static readonly BindableProperty TitleProperty = BindableProperty.Create(
        nameof(Title), typeof(string), typeof(PbPowerRing), "Отключено",
        propertyChanged: (b, _, n) => ((PbPowerRing)b).ApplyText(((PbPowerRing)b)._title, (string?)n, isTitle: true));

    public static readonly BindableProperty SubtitleProperty = BindableProperty.Create(
        nameof(Subtitle), typeof(string), typeof(PbPowerRing), "нажмите для подключения",
        propertyChanged: (b, _, n) => ((PbPowerRing)b).ApplyText(((PbPowerRing)b)._subtitle, (string?)n, isTitle: false));

    public static readonly BindableProperty CommandProperty = BindableProperty.Create(
        nameof(Command), typeof(ICommand), typeof(PbPowerRing));

    public static readonly BindableProperty CommandParameterProperty = BindableProperty.Create(
        nameof(CommandParameter), typeof(object), typeof(PbPowerRing));

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    public bool IsBusy
    {
        get => (bool)GetValue(IsBusyProperty);
        set => SetValue(IsBusyProperty, value);
    }

    public bool IsWarning
    {
        get => (bool)GetValue(IsWarningProperty);
        set => SetValue(IsWarningProperty, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public ICommand? Command
    {
        get => (ICommand?)GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }

    public object? CommandParameter
    {
        get => GetValue(CommandParameterProperty);
        set => SetValue(CommandParameterProperty, value);
    }

    // ---- Events ----

    private void OnLoaded(object? sender, EventArgs e)
    {
        _loaded = true;

        // Начальное состояние без риппла: при первом показе окна не нужен «взрыв».
        ApplyState(animate: false);
    }

    private void OnUnloaded(object? sender, EventArgs e)
    {
        _loaded = false;
        this.AbortAnimation("pulse");
        this.AbortAnimation("ripple");
        this.AbortAnimation("orbit");
        this.AbortAnimation("ring-bounce");
        _orbitRunning = false;
        _orbit.Opacity = 0;
    }

    private void OnTapped(object? sender, TappedEventArgs e)
    {
        if (!_loaded) return;

        var parameter = CommandParameter;
        if (Command?.CanExecute(parameter) == true)
            Command.Execute(parameter);
    }

    // ---- State & animations ----

    private void ApplyState(bool animate)
    {
        var state = IsWarning ? RingState.Warning
            : IsBusy ? RingState.Busy
            : IsOn ? RingState.On
            : RingState.Off;

        var changed = state != _state;
        _state = state;

        var accent = state switch
        {
            RingState.On => Accent,
            RingState.Busy or RingState.Warning => Warn,
            _ => Idle,
        };

        var stroke = state switch
        {
            RingState.On => Accent,
            RingState.Busy or RingState.Warning => Warn,
            _ => StrokeIdle,
        };

        var glow = state switch
        {
            RingState.On => GlowOn,
            RingState.Busy or RingState.Warning => GlowBusy,
            _ => GlowIdle,
        };

        _ring.Stroke = new SolidColorBrush(stroke);
        _title.TextColor = accent;
        _halo.Background = CreateGlowBrush(glow, 0x55);
        _pulse.Background = CreateGlowBrush(glow, 0x99);
        _orbitDot.BackgroundColor = Warn;

        if (IsBusy)
            StartOrbit();
        else
            StopOrbit();

        if (!_loaded)
            return;

        StartPulse();

        if (changed && animate)
        {
            if (state is RingState.On or RingState.Warning)
                Ripple(glow);

            Bounce();
        }
    }

    private void StartPulse()
    {
        this.AbortAnimation("pulse");

        var (min, max, length) = _state switch
        {
            RingState.On => (0.30, 0.72, 2600u),
            RingState.Busy => (0.15, 0.45, 1000u),
            RingState.Warning => (0.18, 0.55, 1400u),
            _ => (0.05, 0.12, 4200u),
        };

        _halo.Opacity = min;

        var animation = new Animation();
        animation.Add(0.0, 0.5, new Animation(v => _halo.Opacity = v, min, max, Easing.SinInOut));
        animation.Add(0.5, 1.0, new Animation(v => _halo.Opacity = v, max, min, Easing.SinInOut));
        animation.Commit(this, "pulse", PulseRate, length, Easing.Linear, null, () => true);
    }

    private void Ripple(Color color)
    {
        this.AbortAnimation("ripple");

        _pulse.Background = CreateGlowBrush(color, 0xBB);
        _pulse.Opacity = 0.62;
        _pulse.Scale = 0.86;

        var animation = new Animation(v =>
        {
            _pulse.Opacity = 0.62 * (1 - v);
            _pulse.Scale = 0.86 + 0.34 * v;
        }, 0, 1, Easing.CubicOut);

        animation.Commit(this, "ripple", 16, 900);
    }

    private void Bounce()
    {
        _ring.CancelAnimations();
        _ring.Scale = 1;

        this.AbortAnimation("ring-bounce");
        var animation = new Animation();
        animation.Add(0.0, 0.35, new Animation(v => _ring.Scale = v, 1.0, 1.045, Easing.CubicOut));
        animation.Add(0.35, 1.0, new Animation(v => _ring.Scale = v, 1.045, 1.0, Easing.CubicInOut));
        animation.Commit(this, "ring-bounce", 16, 380);
    }

    private void StartOrbit()
    {
        if (_orbitRunning) return;

        _orbitRunning = true;
        _orbit.CancelAnimations();
        _orbit.Opacity = 1;

        var animation = new Animation(v => _orbit.Rotation = v, 0, 360, Easing.Linear);
        animation.Commit(this, "orbit", OrbitRate, 2400, Easing.Linear, null,
            () => _orbitRunning && IsBusy);
    }

    private void StopOrbit()
    {
        if (!_orbitRunning && _orbit.Opacity <= 0) return;

        _orbitRunning = false;
        this.AbortAnimation("orbit");
        _ = _orbit.FadeToAsync(0, 180, Easing.CubicOut);
    }

    private void ApplyText(Label label, string? text, bool isTitle)
    {
        var value = text ?? string.Empty;
        var changed = label.Text != value;
        label.Text = value;

        if (!_loaded || !changed) return;

        label.CancelAnimations();
        label.Opacity = 0.35;
        label.TranslationY = isTitle ? 6 : 4;

        _ = Task.WhenAll(
            label.FadeToAsync(1, (uint)(isTitle ? 180 : 220), Easing.CubicOut),
            label.TranslateToAsync(0, 0, (uint)(isTitle ? 220 : 260), Easing.CubicOut));
    }

    private static Border MakeGlow() => new()
    {
        WidthRequest = RingSize,
        HeightRequest = RingSize,
        StrokeThickness = 0,
        Opacity = 0,
        InputTransparent = true,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
    };

    private static RadialGradientBrush CreateGlowBrush(Color color, byte alpha)
    {
        var clear = color.WithAlpha(0f);
        var mid = color.WithAlpha(alpha / 255f);

        return new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            Radius = 0.5,
            GradientStops =
            {
                new GradientStop { Color = clear, Offset = 0.58f },
                new GradientStop { Color = mid, Offset = 0.78f },
                new GradientStop { Color = clear, Offset = 1.0f },
            },
        };
    }
}
