using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Renders a practical subset of LaTeX math natively with WPF drawings. The chat renderer
/// uses it for inline and display formulas so answers do not expose raw <c>$...$</c> markup.
/// </summary>
public sealed class MathView : FrameworkElement
{
    private static readonly FontFamily MathFont = new("Cambria Math, Cambria, Segoe UI Symbol, Segoe UI");
    private readonly MathNode _root;
    private readonly double _fontSize;
    private readonly Brush _foreground;
    private MathStyle? _style;

    public MathView(string latex, bool display, double fontSize, Brush foreground)
    {
        _fontSize = Math.Max(10, fontSize);
        _foreground = foreground;
        IsDisplay = display;
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        _root = LatexParser.Parse(latex ?? string.Empty, display);
    }

    public bool IsDisplay { get; }

    /// <summary>Distance from the math baseline to the bottom of the box.</summary>
    public double Descent
    {
        get
        {
            EnsureLayout();
            return Math.Max(0, _root.Height - _root.Baseline);
        }
    }

    private void EnsureLayout()
    {
        if (_style is not null) return;
        _style = new MathStyle(MathFont, _fontSize, _foreground, 1.0, IsDisplay);
        _root.Layout(_style);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        EnsureLayout();
        return new Size(Math.Max(1, _root.Width + 1), Math.Max(1, _root.Height + 1));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        EnsureLayout();
        base.OnRender(drawingContext);
        drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        _root.Draw(drawingContext, 0, 0.5, _style!);
    }
}

internal sealed record MathStyle(
    FontFamily FontFamily,
    double FontSize,
    Brush Foreground,
    double PixelsPerDip,
    bool Display)
{
    public MathStyle Scale(double factor) => this with { FontSize = FontSize * factor, Display = false };
}

internal abstract class MathNode
{
    public double Width { get; protected set; }
    public double Height { get; protected set; }
    public double Baseline { get; protected set; }

    public abstract void Layout(MathStyle style);
    public abstract void Draw(DrawingContext dc, double x, double y, MathStyle style);
}

internal sealed class EmptyNode : MathNode
{
    public override void Layout(MathStyle style) { Width = 0; Height = 0; Baseline = 0; }
    public override void Draw(DrawingContext dc, double x, double y, MathStyle style) { }
}

internal sealed class SpaceNode : MathNode
{
    private readonly double _widthEm;

    public SpaceNode(double widthEm) => _widthEm = widthEm;

    public override void Layout(MathStyle style)
    {
        Width = Math.Max(0, _widthEm * style.FontSize);
        Height = 0;
        Baseline = 0;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style) { }
}

internal sealed class TextNode : MathNode
{
    private readonly string _text;
    private readonly bool _italic;
    private readonly bool _bold;
    private readonly double _scale;
    private readonly double _leftPadEm;
    private readonly double _rightPadEm;
    private FormattedText? _formatted;
    private double _paddingLeft;
    private double _paddingRight;

    public TextNode(
        string text,
        bool italic = false,
        bool bold = false,
        double leftPadEm = 0,
        double rightPadEm = 0,
        double scale = 1)
    {
        _text = text;
        _italic = italic;
        _bold = bold;
        _leftPadEm = leftPadEm;
        _rightPadEm = rightPadEm;
        _scale = scale;
    }

    public override void Layout(MathStyle style)
    {
        double size = Math.Max(6, style.FontSize * _scale);
        var typeface = new Typeface(
            style.FontFamily,
            _italic ? FontStyles.Italic : FontStyles.Normal,
            _bold ? FontWeights.Bold : FontWeights.Normal,
            FontStretches.Normal);
        _formatted = new FormattedText(
            _text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            size,
            style.Foreground,
            style.PixelsPerDip);
        _paddingLeft = _leftPadEm * style.FontSize;
        _paddingRight = _rightPadEm * style.FontSize;
        Width = Math.Max(1, _formatted.WidthIncludingTrailingWhitespace) + _paddingLeft + _paddingRight;
        Height = _formatted.Height;
        Baseline = _formatted.Baseline;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        if (_formatted is not null)
            dc.DrawText(_formatted, new Point(x + _paddingLeft, y));
    }
}

internal sealed class RowNode : MathNode
{
    private readonly IReadOnlyList<MathNode> _children;

    public RowNode(IReadOnlyList<MathNode> children) => _children = children;

    public override void Layout(MathStyle style)
    {
        double x = 0;
        double maxAscent = 0;
        double maxDescent = 0;
        foreach (var child in _children)
        {
            child.Layout(style);
            x += child.Width;
            maxAscent = Math.Max(maxAscent, child.Baseline);
            maxDescent = Math.Max(maxDescent, child.Height - child.Baseline);
        }
        if (_children.Count == 0)
        {
            Width = Height = Baseline = 0;
            return;
        }
        Width = x;
        Height = maxAscent + maxDescent;
        Baseline = maxAscent;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        double cursor = x;
        foreach (var child in _children)
        {
            child.Draw(dc, cursor, y + Baseline - child.Baseline, style);
            cursor += child.Width;
        }
    }
}

internal sealed class FractionNode : MathNode
{
    private readonly MathNode _numerator;
    private readonly MathNode _denominator;
    private readonly bool _display;
    private double _numX, _barX, _barY, _barW, _barH, _denX, _denY;

    public FractionNode(MathNode numerator, MathNode denominator, bool display)
    {
        _numerator = numerator;
        _denominator = denominator;
        _display = display;
    }

    public override void Layout(MathStyle style)
    {
        var childStyle = style.Scale(style.Display ? 0.94 : 0.84);
        _numerator.Layout(childStyle);
        _denominator.Layout(childStyle);
        double axis = style.FontSize * 0.25;
        double gap = Math.Max(1.5, style.FontSize * 0.10);
        double thickness = Math.Max(1.0, style.FontSize * 0.055);
        double contentW = Math.Max(_numerator.Width, _denominator.Width);
        double padding = style.FontSize * 0.12;

        Width = contentW + padding * 2;
        double top = _numerator.Height + gap;
        Height = top + thickness + gap + _denominator.Height;
        Baseline = Math.Min(Height, top + axis);
        _numX = (Width - _numerator.Width) / 2;
        _barX = padding * 0.4;
        _barW = Width - padding * 0.8;
        _barY = top;
        _barH = thickness;
        _denX = (Width - _denominator.Width) / 2;
        _denY = top + thickness + gap;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        _numerator.Draw(dc, x + _numX, y, style);
        dc.DrawRectangle(style.Foreground, null, new Rect(x + _barX, y + _barY, _barW, _barH));
        _denominator.Draw(dc, x + _denX, y + _denY, style);
    }
}

internal sealed class ScriptNode : MathNode
{
    private readonly MathNode _baseNode;
    private readonly MathNode? _subscript;
    private readonly MathNode? _superscript;
    private double _baseY, _subX, _subY, _supX, _supY;

    public ScriptNode(MathNode baseNode, MathNode? subscript, MathNode? superscript)
    {
        _baseNode = baseNode;
        _subscript = subscript;
        _superscript = superscript;
    }

    public override void Layout(MathStyle style)
    {
        _baseNode.Layout(style);
        var scriptStyle = style.Scale(0.68);
        _superscript?.Layout(scriptStyle);
        _subscript?.Layout(scriptStyle);

        double em = style.FontSize;
        double scriptGap = Math.Max(0.5, em * 0.035);
        double supW = _superscript?.Width ?? 0;
        double subW = _subscript?.Width ?? 0;
        Width = _baseNode.Width + scriptGap + Math.Max(supW, subW);

        double supTop = _superscript is not null
            ? _baseNode.Baseline - em * 0.42 - _superscript.Baseline
            : 0;
        double subTop = _subscript is not null
            ? _baseNode.Baseline + em * 0.16 - _subscript.Baseline
            : 0;

        double top = Math.Min(0, supTop);
        double bottom = _baseNode.Height;
        if (_subscript is not null) bottom = Math.Max(bottom, subTop + _subscript.Height);
        Height = bottom - top;
        Baseline = _baseNode.Baseline - top;
        _baseY = -top;
        _supX = _baseNode.Width + scriptGap;
        _supY = supTop - top;
        _subX = _baseNode.Width + scriptGap;
        _subY = subTop - top;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        _baseNode.Draw(dc, x, y + _baseY, style);
        _superscript?.Draw(dc, x + _supX, y + _supY, style);
        _subscript?.Draw(dc, x + _subX, y + _subY, style);
    }
}

internal sealed class LimitOperatorNode : MathNode
{
    private readonly string _symbol;
    private readonly bool _isIntegral;
    private readonly MathNode? _subscript;
    private readonly MathNode? _superscript;
    private TextNode? _symbolNode;
    private MathNode? _sideScripts;
    private double _symX, _symY, _subX, _subY, _supX, _supY;
    private bool _drawLimits;

    public LimitOperatorNode(string symbol, bool isIntegral, MathNode? subscript, MathNode? superscript)
    {
        _symbol = symbol;
        _isIntegral = isIntegral;
        _subscript = subscript;
        _superscript = superscript;
    }

    public LimitOperatorNode WithScripts(MathNode? subscript, MathNode? superscript) =>
        new(_symbol, _isIntegral, subscript ?? _subscript, superscript ?? _superscript);

    public override void Layout(MathStyle style)
    {
        bool limits = style.Display && !_isIntegral && (_subscript is not null || _superscript is not null);
        _drawLimits = limits;
        double opScale = style.Display ? (_isIntegral ? 1.55 : 1.45) : (_isIntegral ? 1.15 : 1.1);
        _symbolNode = new TextNode(_symbol, scale: opScale);
        _symbolNode.Layout(style);
        var scriptStyle = style.Scale(0.68);

        if (limits)
        {
            _superscript?.Layout(scriptStyle);
            _subscript?.Layout(scriptStyle);
            double supW = _superscript?.Width ?? 0;
            double subW = _subscript?.Width ?? 0;
            double supH = _superscript?.Height ?? 0;
            double subH = _subscript?.Height ?? 0;
            double gap = style.FontSize * 0.06;
            double axis = style.FontSize * 0.25;
            Width = Math.Max(_symbolNode.Width, Math.Max(supW, subW));
            double top = supH > 0 ? supH + gap : 0;
            _symX = (Width - _symbolNode.Width) / 2;
            _symY = top;
            Baseline = top + _symbolNode.Height / 2 + axis;
            double bottom = top + _symbolNode.Height + (_subscript is not null ? gap + subH : 0);
            Height = Math.Max(bottom, Baseline);
            _supX = (Width - supW) / 2;
            _supY = 0;
            _subX = (Width - subW) / 2;
            _subY = top + _symbolNode.Height + gap;
            _sideScripts = null;
        }
        else
        {
            _sideScripts = new ScriptNode(_symbolNode, _subscript, _superscript);
            _sideScripts.Layout(style);
            Width = _sideScripts.Width;
            Height = _sideScripts.Height;
            Baseline = _sideScripts.Baseline;
        }
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        if (!_drawLimits)
        {
            _sideScripts?.Draw(dc, x, y, style);
            return;
        }
        _symbolNode?.Draw(dc, x + _symX, y + _symY, style);
        _superscript?.Draw(dc, x + _supX, y + _supY, style);
        _subscript?.Draw(dc, x + _subX, y + _subY, style);
    }
}

internal sealed class FencedNode : MathNode
{
    private readonly string _left;
    private readonly string _right;
    private readonly MathNode _inner;
    private double _leftW, _rightW, _innerY, _leftY, _rightY;
    private FormattedText? _leftText, _rightText;

    public FencedNode(string left, MathNode inner, string right)
    {
        _left = left;
        _inner = inner;
        _right = right;
    }

    public override void Layout(MathStyle style)
    {
        _inner.Layout(style);
        double targetHeight = Math.Max(style.FontSize * 1.05, _inner.Height);
        double fontSize = style.FontSize;
        if (targetHeight > style.FontSize * 1.35)
            fontSize = style.FontSize * Math.Min(2.6, targetHeight / (style.FontSize * 1.05));
        _leftText = MakeDelimiter(_left, style, fontSize, out _leftW);
        _rightText = MakeDelimiter(_right, style, fontSize, out _rightW);
        double pad = style.FontSize * 0.06;
        Width = _leftW + pad + _inner.Width + pad + _rightW;
        Height = Math.Max(targetHeight, _inner.Height);
        _innerY = Math.Max(0, (Height - _inner.Height) / 2);
        Baseline = _inner.Baseline + _innerY;
        _leftY = (Height - (_leftText?.Height ?? 0)) / 2;
        _rightY = (Height - (_rightText?.Height ?? 0)) / 2;
    }

    private static FormattedText? MakeDelimiter(string delimiter, MathStyle style, double fontSize, out double width)
    {
        width = 0;
        if (string.IsNullOrEmpty(delimiter)) return null;
        var typeface = new Typeface(style.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var text = new FormattedText(
            delimiter,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            style.Foreground,
            style.PixelsPerDip);
        width = Math.Max(1, text.WidthIncludingTrailingWhitespace);
        return text;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        double pad = _leftW > 0 && _inner.Width > 0 ? _leftW / 8 : 0;
        if (_leftText is not null) dc.DrawText(_leftText, new Point(x, y + _leftY));
        _inner.Draw(dc, x + _leftW + pad * 0.5, y + _innerY, style);
        if (_rightText is not null) dc.DrawText(_rightText, new Point(x + _leftW + pad + _inner.Width + pad, y + _rightY));
    }
}

internal sealed class RadicalNode : MathNode
{
    private readonly MathNode _radicand;
    private readonly MathNode? _index;
    private double _signW, _innerY, _barY, _barH, _indexY, _rule;

    public RadicalNode(MathNode radicand, MathNode? index)
    {
        _radicand = radicand;
        _index = index;
    }

    public override void Layout(MathStyle style)
    {
        _radicand.Layout(style);
        _index?.Layout(style.Scale(0.55));
        double pad = style.FontSize * 0.18;
        double topPad = style.FontSize * 0.14;
        _rule = Math.Max(1, style.FontSize * 0.05);
        _signW = style.FontSize * 0.62;
        _indexY = topPad - (_index?.Baseline ?? 0) * 0.45;
        _innerY = topPad + _rule + style.FontSize * 0.06;
        _barY = topPad;
        _barH = _rule;
        Width = (_index?.Width ?? 0) * 0.6 + _signW + _radicand.Width + pad;
        Height = Math.Max(_innerY + _radicand.Height, topPad + _rule + (_index?.Height ?? 0));
        Baseline = _innerY + _radicand.Baseline;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        double signX = (_index?.Width ?? 0) * 0.6;
        var pen = new Pen(style.Foreground, _rule);
        pen.Freeze();
        double sx = x + signX;
        double top = y + _barY + _barH;
        double mid = y + _innerY + _radicand.Height * 0.58;
        double bottom = y + _innerY + _radicand.Height;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(sx + _signW * 0.06, mid - _rule), false, false);
            g.LineTo(new Point(sx + _signW * 0.28, mid), true, false);
            g.LineTo(new Point(sx + _signW * 0.56, bottom), true, false);
            g.LineTo(new Point(sx + _signW, top), true, false);
            g.LineTo(new Point(x + Width, top), true, false);
        }
        geometry.Freeze();
        dc.DrawGeometry(null, pen, geometry);
        _index?.Draw(dc, x, y + _indexY, style);
        _radicand.Draw(dc, sx + _signW + style.FontSize * 0.04, y + _innerY, style);
    }
}

internal sealed class AccentNode : MathNode
{
    private readonly MathNode _inner;
    private readonly TextNode _accentNode;
    private double _innerY;

    public AccentNode(MathNode inner, string accent)
    {
        _inner = inner;
        _accentNode = new TextNode(accent, scale: 0.75);
    }

    public override void Layout(MathStyle style)
    {
        _inner.Layout(style);
        _accentNode.Layout(style);
        double extra = style.FontSize * 0.22;
        Width = Math.Max(_inner.Width, _accentNode.Width);
        Height = extra + _inner.Height;
        Baseline = extra + _inner.Baseline;
        _innerY = extra;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        _inner.Draw(dc, x + (Width - _inner.Width) / 2, y + _innerY, style);
        _accentNode.Draw(dc, x + (Width - _accentNode.Width) / 2, y, style);
    }
}

internal sealed class MatrixNode : MathNode
{
    private readonly IReadOnlyList<IReadOnlyList<MathNode>> _rows;
    private readonly IReadOnlyList<bool> _alignRight;
    private readonly double[] _colWidths;
    private readonly double[] _rowHeights;
    private readonly double[] _rowBaselines;
    private readonly double[] _colX;
    private readonly double[] _rowY;
    private double _colGap, _rowGap;

    public MatrixNode(IReadOnlyList<IReadOnlyList<MathNode>> rows, IReadOnlyList<bool> alignRight)
    {
        _rows = rows;
        _alignRight = alignRight;
        int cols = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        _colWidths = new double[cols];
        _rowHeights = new double[rows.Count];
        _rowBaselines = new double[rows.Count];
        _colX = new double[cols];
        _rowY = new double[rows.Count];
    }

    public override void Layout(MathStyle style)
    {
        _colGap = style.FontSize * 0.7;
        _rowGap = style.FontSize * 0.32;
        var cellStyle = style with { Display = false };
        Array.Clear(_colWidths, 0, _colWidths.Length);
        for (int r = 0; r < _rows.Count; r++)
        {
            double maxAscent = 0;
            double maxDescent = 0;
            for (int c = 0; c < _rows[r].Count; c++)
            {
                var cell = _rows[r][c];
                cell.Layout(cellStyle);
                if (c < _colWidths.Length) _colWidths[c] = Math.Max(_colWidths[c], cell.Width);
                maxAscent = Math.Max(maxAscent, cell.Baseline);
                maxDescent = Math.Max(maxDescent, cell.Height - cell.Baseline);
            }
            _rowBaselines[r] = maxAscent;
            _rowHeights[r] = maxAscent + maxDescent;
        }

        double x = 0;
        for (int c = 0; c < _colWidths.Length; c++)
        {
            _colX[c] = x;
            x += _colWidths[c];
            if (c < _colWidths.Length - 1) x += _colGap;
        }
        Width = x;
        double y = 0;
        for (int r = 0; r < _rows.Count; r++)
        {
            _rowY[r] = y;
            y += _rowHeights[r];
            if (r < _rows.Count - 1) y += _rowGap;
        }
        Height = y;
        Baseline = _rows.Count > 0 ? _rowBaselines[0] : 0;
    }

    public override void Draw(DrawingContext dc, double x, double y, MathStyle style)
    {
        for (int r = 0; r < _rows.Count; r++)
        {
            for (int c = 0; c < _rows[r].Count; c++)
            {
                var cell = _rows[r][c];
                bool right = c < _alignRight.Count && _alignRight[c];
                double cw = c < _colWidths.Length ? _colWidths[c] : cell.Width;
                double cx = c < _colX.Length ? _colX[c] : 0;
                double dx = right ? cx + cw - cell.Width : cx + (cw - cell.Width) / 2;
                cell.Draw(dc, x + dx, y + _rowY[r] + _rowBaselines[r] - cell.Baseline, style);
            }
        }
    }
}

internal enum MathTokenKind
{
    Char,
    Command,
    OpenBrace,
    CloseBrace,
    Superscript,
    Subscript,
    Alignment,
    LineBreak
}

internal readonly record struct MathToken(MathTokenKind Kind, string Text, string? Arg = null);

[Flags]
internal enum MathStop
{
    None = 0,
    Brace = 1,
    Right = 2,
    Environment = 4
}

internal sealed class LatexParser
{
    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε",
        ["varepsilon"] = "ϵ", ["zeta"] = "ζ", ["eta"] = "η", ["theta"] = "θ", ["vartheta"] = "ϑ",
        ["iota"] = "ι", ["kappa"] = "κ", ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν",
        ["xi"] = "ξ", ["pi"] = "π", ["varpi"] = "ϖ", ["rho"] = "ρ", ["varrho"] = "ϱ",
        ["sigma"] = "σ", ["varsigma"] = "ς", ["tau"] = "τ", ["upsilon"] = "υ", ["phi"] = "φ",
        ["varphi"] = "ϕ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω",
        ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ", ["Xi"] = "Ξ",
        ["Pi"] = "Π", ["Sigma"] = "Σ", ["Upsilon"] = "Υ", ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
        ["le"] = "≤", ["leq"] = "≤", ["leqslant"] = "≤", ["ge"] = "≥", ["geq"] = "≥", ["geqslant"] = "≥",
        ["ne"] = "≠", ["neq"] = "≠", ["approx"] = "≈", ["equiv"] = "≡", ["sim"] = "∼",
        ["simeq"] = "≃", ["cong"] = "≅", ["propto"] = "∝", ["ll"] = "≪", ["gg"] = "≫",
        ["in"] = "∈", ["notin"] = "∉", ["ni"] = "∋", ["subset"] = "⊂", ["subseteq"] = "⊆",
        ["supset"] = "⊃", ["supseteq"] = "⊇", ["cup"] = "∪", ["cap"] = "∩",
        ["emptyset"] = "∅", ["varnothing"] = "∅", ["setminus"] = "∖",
        ["times"] = "×", ["div"] = "÷", ["cdot"] = "⋅", ["pm"] = "±", ["mp"] = "∓",
        ["ast"] = "∗", ["star"] = "⋆", ["circ"] = "∘", ["bullet"] = "∙", ["oplus"] = "⊕", ["otimes"] = "⊗",
        ["to"] = "→", ["rightarrow"] = "→", ["Rightarrow"] = "⇒", ["implies"] = "⟹",
        ["leftarrow"] = "←", ["Leftarrow"] = "⇐", ["leftrightarrow"] = "↔",
        ["Leftrightarrow"] = "⇔", ["iff"] = "⟺", ["mapsto"] = "↦", ["uparrow"] = "↑", ["downarrow"] = "↓",
        ["infty"] = "∞", ["partial"] = "∂", ["nabla"] = "∇", ["forall"] = "∀", ["exists"] = "∃",
        ["nexists"] = "∄", ["neg"] = "¬", ["lnot"] = "¬", ["land"] = "∧", ["wedge"] = "∧",
        ["lor"] = "∨", ["vee"] = "∨", ["angle"] = "∠", ["degree"] = "°", ["prime"] = "′",
        ["ell"] = "ℓ", ["hbar"] = "ℏ", ["Re"] = "ℜ", ["Im"] = "ℑ", ["aleph"] = "ℵ",
        ["therefore"] = "∴", ["because"] = "∵", ["ldots"] = "…", ["dots"] = "…", ["cdots"] = "⋯",
        ["vdots"] = "⋮", ["ddots"] = "⋱", ["lt"] = "<", ["gt"] = ">", ["vert"] = "|",
        ["Vert"] = "‖", ["|"] = "‖", ["lvert"] = "|", ["rvert"] = "|", ["lVert"] = "‖", ["rVert"] = "‖",
        ["langle"] = "⟨", ["rangle"] = "⟩", ["lfloor"] = "⌊", ["rfloor"] = "⌋",
        ["lceil"] = "⌈", ["rceil"] = "⌉", ["%"] = "%", ["_"] = "_", ["&"] = "&", ["#"] = "#",
        ["$"] = "$", ["{"] = "{", ["}"] = "}", ["backslash"] = "\\"
    };

    private static readonly Dictionary<string, string> LargeOperators = new(StringComparer.Ordinal)
    {
        ["sum"] = "∑", ["prod"] = "∏", ["coprod"] = "∐", ["bigcup"] = "⋃", ["bigcap"] = "⋂",
        ["bigvee"] = "⋁", ["bigwedge"] = "⋀", ["int"] = "∫", ["iint"] = "∬", ["iiint"] = "∭", ["oint"] = "∮"
    };

    private static readonly HashSet<string> IntegralOperators = new(StringComparer.Ordinal) { "int", "iint", "iiint", "oint" };

    private static readonly HashSet<string> RawArgumentCommands = new(StringComparer.Ordinal)
    {
        "text", "textrm", "textnormal", "textup", "textbf", "textit", "textsf", "texttt",
        "mathrm", "mathbf", "mathit", "mathsf", "mathtt", "mathbb", "mathcal", "operatorname",
        "begin", "end"
    };

    private readonly List<MathToken> _tokens;
    private readonly bool _display;
    private int _pos;

    private LatexParser(List<MathToken> tokens, bool display)
    {
        _tokens = tokens;
        _display = display;
    }

    public static MathNode Parse(string latex, bool display)
    {
        try
        {
            var tokens = Tokenize(latex);
            var parser = new LatexParser(tokens, display);
            var node = parser.ParseExpression(MathStop.None);
            if (node is EmptyNode && !string.IsNullOrWhiteSpace(latex))
                return new TextNode(latex);
            return node;
        }
        catch
        {
            return new TextNode(latex);
        }
    }

    private static List<MathToken> Tokenize(string s)
    {
        var tokens = new List<MathToken>();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c == '%')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            switch (c)
            {
                case '{':
                    tokens.Add(new MathToken(MathTokenKind.OpenBrace, "{"));
                    i++;
                    continue;
                case '}':
                    tokens.Add(new MathToken(MathTokenKind.CloseBrace, "}"));
                    i++;
                    continue;
                case '^':
                    tokens.Add(new MathToken(MathTokenKind.Superscript, "^"));
                    i++;
                    continue;
                case '_':
                    tokens.Add(new MathToken(MathTokenKind.Subscript, "_"));
                    i++;
                    continue;
                case '&':
                    tokens.Add(new MathToken(MathTokenKind.Alignment, "&"));
                    i++;
                    continue;
                case '~':
                    tokens.Add(new MathToken(MathTokenKind.Command, "quad"));
                    i++;
                    continue;
                case '\\':
                    if (i + 1 >= s.Length)
                    {
                        tokens.Add(new MathToken(MathTokenKind.Command, "backslash"));
                        i++;
                        continue;
                    }
                    char next = s[i + 1];
                    if (char.IsLetter(next))
                    {
                        int start = i + 1;
                        int end = start;
                        while (end < s.Length && char.IsLetter(s[end])) end++;
                        string name = s[start..end];
                        i = end;
                        if (RawArgumentCommands.Contains(name) && i < s.Length && s[i] == '{')
                        {
                            string raw = ReadBalanced(s, ref i);
                            tokens.Add(new MathToken(MathTokenKind.Command, name, raw));
                        }
                        else
                        {
                            tokens.Add(new MathToken(MathTokenKind.Command, name));
                        }
                        continue;
                    }
                    if (next == '\\')
                    {
                        tokens.Add(new MathToken(MathTokenKind.LineBreak, "newline"));
                        i += 2;
                        continue;
                    }
                    string single = next == ' ' ? "space" : next.ToString();
                    tokens.Add(new MathToken(MathTokenKind.Command, single));
                    i += 2;
                    continue;
                default:
                    tokens.Add(new MathToken(MathTokenKind.Char, c.ToString()));
                    i++;
                    continue;
            }
        }
        return tokens;
    }

    private static string ReadBalanced(string s, ref int i)
    {
        int start = i + 1;
        int depth = 0;
        i++;
        while (i < s.Length)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i += 2;
                continue;
            }
            if (s[i] == '{')
            {
                depth++;
            }
            else if (s[i] == '}')
            {
                if (depth == 0)
                {
                    string raw = s[start..i];
                    i++;
                    return raw;
                }
                depth--;
            }
            i++;
        }
        return s[start..];
    }

    private MathNode ParseExpression(MathStop stop)
    {
        var items = new List<MathNode>();
        while (_pos < _tokens.Count)
        {
            var token = _tokens[_pos];
            if ((stop & MathStop.Brace) != 0 && token.Kind == MathTokenKind.CloseBrace) break;
            if ((stop & MathStop.Right) != 0 && token.Kind == MathTokenKind.Command && token.Text == "right") break;
            if ((stop & MathStop.Environment) != 0)
            {
                if (token.Kind is MathTokenKind.Alignment or MathTokenKind.LineBreak) break;
                if (token.Kind == MathTokenKind.Command && token.Text == "end") break;
            }
            if (token.Kind == MathTokenKind.CloseBrace)
            {
                _pos++;
                continue;
            }
            if (token.Kind is MathTokenKind.Alignment or MathTokenKind.LineBreak)
            {
                _pos++;
                continue;
            }
            if (token.Kind is MathTokenKind.Superscript or MathTokenKind.Subscript)
            {
                items.Add(ParseScripts(new EmptyNode()));
                continue;
            }
            var atom = ParseAtom();
            if (atom is null) continue;
            items.Add(ParseScripts(atom));
        }
        return BuildRow(items);
    }

    private MathNode ParseScripts(MathNode atom)
    {
        MathNode? sub = null;
        MathNode? sup = null;
        while (_pos < _tokens.Count && _tokens[_pos].Kind is MathTokenKind.Superscript or MathTokenKind.Subscript)
        {
            bool isSup = _tokens[_pos].Kind == MathTokenKind.Superscript;
            _pos++;
            var arg = ParseScriptArgument();
            if (isSup)
                sup = sup is null ? arg : new RowNode(new[] { sup, arg });
            else
                sub = sub is null ? arg : new RowNode(new[] { sub, arg });
        }
        if (sub is null && sup is null) return atom;
        if (atom is LimitOperatorNode op) return op.WithScripts(sub, sup);
        return new ScriptNode(atom, sub, sup);
    }

    private MathNode ParseScriptArgument()
    {
        if (_pos >= _tokens.Count) return new EmptyNode();
        if (_tokens[_pos].Kind == MathTokenKind.OpenBrace)
        {
            _pos++;
            var node = ParseExpression(MathStop.Brace);
            if (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.CloseBrace) _pos++;
            return node;
        }
        return ParseAtom() ?? new EmptyNode();
    }

    private MathNode? ParseAtom()
    {
        if (_pos >= _tokens.Count) return null;
        var token = _tokens[_pos++];
        if (token.Kind == MathTokenKind.OpenBrace)
        {
            var inner = ParseExpression(MathStop.Brace);
            if (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.CloseBrace) _pos++;
            return inner;
        }
        if (token.Kind == MathTokenKind.Char) return ParseCharacter(token.Text);
        if (token.Kind != MathTokenKind.Command) return null;

        string name = token.Text;
        switch (name)
        {
            case "frac":
            case "dfrac":
            case "tfrac":
            case "cfrac":
            {
                var num = ParseRequiredGroup();
                var den = ParseRequiredGroup();
                return new FractionNode(num, den, name != "tfrac" && _display);
            }
            case "sqrt":
            {
                MathNode? index = null;
                if (PeekChar("["))
                {
                    _pos++;
                    var indexParts = new List<MathNode>();
                    while (_pos < _tokens.Count && !IsChar(_tokens[_pos], "]"))
                    {
                        if (_tokens[_pos].Kind == MathTokenKind.CloseBrace)
                        {
                            _pos++;
                            continue;
                        }
                        var part = ParseAtom();
                        if (part is not null) indexParts.Add(ParseScripts(part));
                    }
                    if (PeekChar("]")) _pos++;
                    index = BuildRow(indexParts);
                }
                return new RadicalNode(ParseRequiredGroup(), index);
            }
            case "text":
            case "textrm":
            case "textnormal":
            case "textup":
            case "textsf":
            case "texttt":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty));
            case "textbf":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty), bold: true);
            case "textit":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty), italic: true);
            case "mathrm":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty));
            case "mathbf":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty), bold: true);
            case "mathit":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty), italic: true);
            case "operatorname":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty));
            case "mathbb":
                return new TextNode(ToBlackboard(DecodeRawText(token.Arg ?? string.Empty)));
            case "mathcal":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty), italic: true);
            case "mathsf":
            case "mathtt":
                return new TextNode(DecodeRawText(token.Arg ?? string.Empty));
            case "left":
                return ParseLeftRight();
            case "right":
                ConsumeDelimiter();
                return new EmptyNode();
            case "begin":
                return ParseEnvironment(token.Arg ?? string.Empty);
            case "end":
                return new EmptyNode();
            case "limits":
            case "nolimits":
            case "displaystyle":
            case "textstyle":
            case "scriptstyle":
                return new EmptyNode();
            case "overline":
            case "bar":
                return new AccentNode(ParseRequiredGroup(), "¯");
            case "hat":
            case "widehat":
                return new AccentNode(ParseRequiredGroup(), "^");
            case "tilde":
                return new AccentNode(ParseRequiredGroup(), "~");
            case "vec":
                return new AccentNode(ParseRequiredGroup(), "→");
            case "dot":
                return new AccentNode(ParseRequiredGroup(), "˙");
            case "ddot":
                return new AccentNode(ParseRequiredGroup(), "¨");
            case "quad":
                return new SpaceNode(1.0);
            case "qquad":
                return new SpaceNode(2.0);
            case ",":
                return new SpaceNode(0.17);
            case ":":
            case ">":
                return new SpaceNode(0.22);
            case ";":
                return new SpaceNode(0.28);
            case "!":
                return new SpaceNode(0.0);
            case "space":
                return new SpaceNode(0.25);
            case "newline":
                return new SpaceNode(0.6);
        }

        if (LargeOperators.TryGetValue(name, out var symbol))
            return new LimitOperatorNode(symbol, IntegralOperators.Contains(name), null, null);

        if (name is "lim" or "max" or "min" or "sup" or "inf" or "arg" or "det" or "sin" or "cos" or "tan"
            or "log" or "ln" or "exp" or "gcd" or "Pr")
        {
            if (name is "lim" or "max" or "min" or "sup" or "inf")
                return new LimitOperatorNode(name, false, null, null);
            return new TextNode(name, leftPadEm: 0.05, rightPadEm: 0.12);
        }

        if (Symbols.TryGetValue(name, out var mapped))
            return new TextNode(mapped);

        return new TextNode(name, leftPadEm: 0.04, rightPadEm: 0.04);
    }

    private MathNode ParseCharacter(string c)
    {
        switch (c)
        {
            case "-":
                return new TextNode("−", leftPadEm: 0.16, rightPadEm: 0.16);
            case "+":
            case "=":
            case "<":
            case ">":
                return new TextNode(c, leftPadEm: 0.18, rightPadEm: 0.18);
            case "*":
                return new TextNode("∗", leftPadEm: 0.12, rightPadEm: 0.12);
            case ",":
                return new TextNode(",", rightPadEm: 0.16);
            case ";":
                return new TextNode(";", rightPadEm: 0.16);
            case ":":
                return new TextNode(":", rightPadEm: 0.12);
            case "'":
                return new TextNode("′");
            case "(":
            case ")":
            case "[":
            case "]":
            case "|":
            case "/":
            case "!":
            case "?":
            case ".":
                return new TextNode(c);
            default:
                if (char.IsLetter(c[0]))
                {
                    string run = c;
                    while (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.Char &&
                           _tokens[_pos].Text.Length == 1 && char.IsLetter(_tokens[_pos].Text[0]))
                    {
                        run += _tokens[_pos].Text;
                        _pos++;
                    }
                    return new TextNode(run, italic: true);
                }
                if (char.IsDigit(c[0]))
                {
                    string run = c;
                    while (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.Char &&
                           _tokens[_pos].Text.Length == 1 &&
                           (char.IsDigit(_tokens[_pos].Text[0]) || _tokens[_pos].Text[0] == '.'))
                    {
                        run += _tokens[_pos].Text;
                        _pos++;
                    }
                    return new TextNode(run);
                }
                return new TextNode(c);
        }
    }

    private MathNode ParseRequiredGroup()
    {
        if (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.OpenBrace)
        {
            _pos++;
            var node = ParseExpression(MathStop.Brace);
            if (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.CloseBrace) _pos++;
            return node;
        }
        return ParseAtom() ?? new EmptyNode();
    }

    private MathNode ParseLeftRight()
    {
        string left = ConsumeDelimiter();
        var inner = ParseExpression(MathStop.Right);
        string right = string.Empty;
        if (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.Command && _tokens[_pos].Text == "right")
        {
            _pos++;
            right = ConsumeDelimiter();
        }
        return new FencedNode(left, inner, right);
    }

    private string ConsumeDelimiter()
    {
        if (_pos >= _tokens.Count) return string.Empty;
        var token = _tokens[_pos++];
        if (token.Kind == MathTokenKind.Char)
            return token.Text == "." ? string.Empty : token.Text;
        if (token.Kind == MathTokenKind.Command)
        {
            if (token.Text == ".") return string.Empty;
            if (Symbols.TryGetValue(token.Text, out var mapped)) return mapped;
            return token.Text;
        }
        return string.Empty;
    }

    private MathNode ParseEnvironment(string envName)
    {
        string env = envName.Trim();
        if (env is "array" or "align" or "align*" or "aligned" or "alignedat")
        {
            if (_pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.OpenBrace)
            {
                _pos++;
                int depth = 1;
                while (_pos < _tokens.Count && depth > 0)
                {
                    if (_tokens[_pos].Kind == MathTokenKind.OpenBrace) depth++;
                    else if (_tokens[_pos].Kind == MathTokenKind.CloseBrace) depth--;
                    _pos++;
                }
            }
        }

        var rows = new List<IReadOnlyList<MathNode>>();
        var currentRow = new List<MathNode>();
        while (_pos < _tokens.Count)
        {
            var cell = ParseExpression(MathStop.Environment);
            currentRow.Add(cell);
            if (_pos >= _tokens.Count) break;
            var sep = _tokens[_pos];
            if (sep.Kind == MathTokenKind.Alignment)
            {
                _pos++;
                continue;
            }
            if (sep.Kind == MathTokenKind.LineBreak)
            {
                _pos++;
                rows.Add(currentRow);
                currentRow = new List<MathNode>();
                continue;
            }
            if (sep.Kind == MathTokenKind.Command && sep.Text == "end")
            {
                _pos++;
                break;
            }
            break;
        }
        if (currentRow.Count > 1 || (currentRow.Count == 1 && currentRow[0].Width > 0))
            rows.Add(currentRow);
        if (rows.Count == 0) rows.Add(new List<MathNode> { new EmptyNode() });

        bool align = env is "align" or "align*" or "aligned" or "alignedat";
        int cols = rows.Max(r => r.Count);
        var alignRight = new bool[cols];
        if (env is "cases" or "dcases")
        {
            if (alignRight.Length > 0) alignRight[0] = true;
        }
        else if (align)
        {
            for (int i = 0; i < cols; i++) alignRight[i] = i % 2 == 0;
        }

        MathNode matrix = new MatrixNode(rows, alignRight);
        return env switch
        {
            "pmatrix" => new FencedNode("(", matrix, ")"),
            "bmatrix" => new FencedNode("[", matrix, "]"),
            "Bmatrix" => new FencedNode("{", matrix, "}"),
            "vmatrix" => new FencedNode("|", matrix, "|"),
            "Vmatrix" => new FencedNode("‖", matrix, "‖"),
            "cases" or "dcases" => new FencedNode("{", matrix, string.Empty),
            _ => matrix
        };
    }

    private static MathNode BuildRow(List<MathNode> items)
    {
        if (items.Count == 0) return new EmptyNode();
        if (items.Count == 1) return items[0];
        return new RowNode(items);
    }

    private bool PeekChar(string c) =>
        _pos < _tokens.Count && _tokens[_pos].Kind == MathTokenKind.Char && _tokens[_pos].Text == c;

    private static bool IsChar(MathToken token, string c) =>
        token.Kind == MathTokenKind.Char && token.Text == c;

    private static string DecodeRawText(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '~')
            {
                sb.Append(' ');
                continue;
            }
            if (c == '\\' && i + 1 < raw.Length)
            {
                char n = raw[i + 1];
                if (n is '%' or '_' or '&' or '#' or '$' or '{' or '}' or ' ')
                {
                    sb.Append(n);
                    i++;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string ToBlackboard(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(c switch
            {
                'C' => 'ℂ', 'H' => 'ℍ', 'N' => 'ℕ', 'P' => 'ℙ', 'Q' => 'ℚ', 'R' => 'ℝ', 'Z' => 'ℤ',
                _ => c
            });
        }
        return sb.ToString();
    }
}
