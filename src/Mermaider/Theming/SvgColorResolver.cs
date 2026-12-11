using System.Globalization;
using System.Text;

namespace Mermaider.Theming;

/// <summary>
/// Rewrites the CSS expressions in a Mermaider SVG (<c>var(--x)</c> and <c>color-mix(in srgb, …)</c>) to literal colours,
/// for renderers that are not browsers (Svg.Skia, SharpVectors, librsvg, CoreGraphics …) and do not evaluate them.
/// Opaque colours become <c>#RRGGBB</c>, translucent ones <c>rgba(r,g,b,a)</c>. An expression it cannot evaluate is left
/// exactly as it was; nothing is dropped. The output no longer follows CSS custom properties, so live theme switching
/// is lost.
/// </summary>
public static class SvgColorResolver
{
	private const int MaxDepth = 32;

	/// <summary>Resolves every <c>var()</c> and <c>color-mix()</c> in <paramref name="svg"/> to a literal colour.</summary>
	public static string Resolve(string svg)
	{
		ArgumentNullException.ThrowIfNull(svg);
		if (svg.IndexOf("var(", StringComparison.Ordinal) < 0 && svg.IndexOf("color-mix(", StringComparison.Ordinal) < 0)
			return svg;

		var resolver = new Evaluator(CollectProperties(svg));
		var sb = new StringBuilder(svg.Length);
		var i = 0;
		while (i < svg.Length)
		{
			var next = NextExpression(svg, i);
			if (next < 0)
			{
				_ = sb.Append(svg, i, svg.Length - i);
				break;
			}

			_ = sb.Append(svg, i, next - i);
			var end = MatchParen(svg, next);
			if (end < 0)
			{
				_ = sb.Append(svg, next, svg.Length - next);
				break;
			}

			var expression = svg[next..(end + 1)];
			if (resolver.TryEvaluate(expression, 0, out var color))
				_ = sb.Append(Format(color));
			else if (resolver.TryResolveLiteral(expression, out var literal))
				_ = sb.Append(literal);
			else
				_ = sb.Append(expression);
			i = end + 1;
		}

		return sb.ToString();
	}

	/// <summary>Index of the next <c>var(</c> or <c>color-mix(</c> at or after <paramref name="from"/>, or -1.</summary>
	private static int NextExpression(string s, int from)
	{
		var v = s.IndexOf("var(", from, StringComparison.Ordinal);
		var c = s.IndexOf("color-mix(", from, StringComparison.Ordinal);
		return v < 0 ? c : c < 0 ? v : Math.Min(v, c);
	}

	/// <summary>Index of the <c>)</c> that closes the first <c>(</c> at or after <paramref name="start"/>, or -1.</summary>
	private static int MatchParen(string s, int start)
	{
		var depth = 0;
		for (var i = s.IndexOf('(', start); i >= 0 && i < s.Length; i++)
		{
			if (s[i] == '(')
				depth++;
			else if (s[i] == ')' && --depth == 0)
				return i;
		}

		return -1;
	}

	/// <summary>
	/// Custom-property declarations (<c>--name: value</c>) anywhere in the SVG. A name declared with different values in
	/// different places is ambiguous without CSS scoping, so it is left out and its uses stay unresolved.
	/// </summary>
	private static Dictionary<string, string> CollectProperties(string svg)
	{
		var map = new Dictionary<string, string>(StringComparer.Ordinal);
		var ambiguous = new HashSet<string>(StringComparer.Ordinal);
		var i = 0;
		while ((i = svg.IndexOf("--", i, StringComparison.Ordinal)) >= 0)
		{
			var nameStart = i;
			var p = i + 2;
			while (p < svg.Length && (char.IsLetterOrDigit(svg[p]) || svg[p] is '-' or '_'))
				p++;
			var nameEnd = p;
			while (p < svg.Length && svg[p] == ' ')
				p++;
			// a declaration: preceded by a boundary, followed by ':'
			var boundary = nameStart == 0 || svg[nameStart - 1] is ' ' or '\t' or '\n' or '\r' or ';' or '{' or '"' or '\'';
			if (!boundary || nameEnd == nameStart + 2 || p >= svg.Length || svg[p] != ':')
			{
				i = Math.Max(nameEnd, i + 2);
				continue;
			}

			var valueStart = p + 1;
			var depth = 0;
			var q = valueStart;
			for (; q < svg.Length; q++)
			{
				var ch = svg[q];
				if (ch == '(')
					depth++;
				else if (ch == ')')
					depth--;
				else if (depth <= 0 && ch is ';' or '}' or '"' or '\'')
					break;
			}

			var name = svg[nameStart..nameEnd];
			var value = svg[valueStart..q].Trim();
			if (value.Length > 0)
			{
				if (map.TryGetValue(name, out var existing) && existing != value)
					_ = ambiguous.Add(name);
				else
					map[name] = value;
			}

			i = q;
		}

		foreach (var name in ambiguous)
			_ = map.Remove(name);
		return map;
	}

	private static string Format(Rgba c)
	{
		var r = Clamp(c.R);
		var g = Clamp(c.G);
		var b = Clamp(c.B);
		if (c.A >= 0.9995)
			return $"#{r:X2}{g:X2}{b:X2}";
		var a = Math.Round(Math.Clamp(c.A, 0, 1), 3).ToString("0.###", CultureInfo.InvariantCulture);
		return $"rgba({r},{g},{b},{a})";
	}

	private static int Clamp(double v) => (int)Math.Round(Math.Clamp(v, 0, 255));

	/// <summary>A colour with straight (non-premultiplied) channels 0–255 and alpha 0–1.</summary>
	private readonly record struct Rgba(double R, double G, double B, double A);

	private sealed class Evaluator
	{
		private readonly Dictionary<string, string> _properties;
		private readonly Dictionary<string, Rgba?> _memo = [with(StringComparer.Ordinal)];
		private readonly HashSet<string> _active = [with(StringComparer.Ordinal)];

		internal Evaluator(Dictionary<string, string> properties) => _properties = properties;

		internal bool TryEvaluate(string text, int depth, out Rgba color)
		{
			color = default;
			text = text.Trim();
			if (depth > MaxDepth || text.Length == 0)
				return false;

			if (text.StartsWith("var(", StringComparison.Ordinal) && MatchParen(text, 0) == text.Length - 1)
				return EvaluateVar(text[4..^1], depth, out color);
			if (text.StartsWith("color-mix(", StringComparison.Ordinal) && MatchParen(text, 0) == text.Length - 1)
				return EvaluateMix(text[10..^1], depth, out color);
			return TryParseLiteral(text, out color);
		}

		/// <summary>
		/// A plain <c>var(--name)</c> that is not a colour (a font size, say) becomes its declared value, provided that
		/// value holds no further expressions.
		/// </summary>
		internal bool TryResolveLiteral(string expression, out string literal)
		{
			literal = "";
			if (!expression.StartsWith("var(", StringComparison.Ordinal) || MatchParen(expression, 0) != expression.Length - 1)
				return false;
			var parts = SplitTopLevel(expression[4..^1]);
			if (parts.Count != 1 || !_properties.TryGetValue(parts[0].Trim(), out var value))
				return false;
			value = value.Trim();
			if (value.Length == 0 || value.Contains("var(", StringComparison.Ordinal) || value.Contains("color-mix(", StringComparison.Ordinal))
				return false;
			literal = value;
			return true;
		}

		private bool EvaluateVar(string args, int depth, out Rgba color)
		{
			color = default;
			var parts = SplitTopLevel(args);
			if (parts.Count == 0)
				return false;
			var name = parts[0].Trim();
			if (!name.StartsWith("--", StringComparison.Ordinal))
				return false;

			if (_properties.TryGetValue(name, out var value) && _active.Add(name))
			{
				try
				{
					if (_memo.TryGetValue(name, out var cached))
					{
						if (cached is { } known)
						{
							color = known;
							return true;
						}
					}
					else
					{
						var ok = TryEvaluate(value, depth + 1, out var evaluated);
						_memo[name] = ok ? evaluated : null;
						if (ok)
						{
							color = evaluated;
							return true;
						}
					}
				}
				finally
				{
					_ = _active.Remove(name);
				}
			}

			// the property is unset (or unusable): the fallback, which is everything after the first comma
			if (parts.Count > 1)
			{
				var comma = args.IndexOf(',');
				return TryEvaluate(args[(comma + 1)..], depth + 1, out color);
			}

			return false;
		}

		private bool EvaluateMix(string args, int depth, out Rgba color)
		{
			color = default;
			var parts = SplitTopLevel(args);
			if (parts.Count != 3 || parts[0].Trim() != "in srgb")
				return false;

			if (!TrySplitWeighted(parts[1], out var aText, out var aWeight) || !TrySplitWeighted(parts[2], out var bText, out var bWeight))
				return false;
			if (!TryEvaluate(aText, depth + 1, out var a) || !TryEvaluate(bText, depth + 1, out var b))
				return false;

			double wa;
			double wb;
			switch (aWeight, bWeight)
			{
				case (null, null):
					wa = 50;
					wb = 50;
					break;
				case ({ } x, null):
					wa = x;
					wb = 100 - x;
					break;
				case (null, { } y):
					wb = y;
					wa = 100 - y;
					break;
				default:
					wa = aWeight.Value;
					wb = bWeight.Value;
					break;
			}

			var sum = wa + wb;
			if (sum <= 0)
				return false;
			// weights that do not add up to 100 are normalised; below 100 the result is scaled in alpha (CSS Color 5)
			var alphaScale = Math.Min(sum, 100) / 100;
			wa /= sum;
			wb /= sum;

			// premultiplied interpolation, as CSS does it
			var alpha = (a.A * wa) + (b.A * wb);
			if (alpha <= 0)
			{
				color = new Rgba(0, 0, 0, 0);
				return true;
			}

			color = new Rgba(
				((a.R * a.A * wa) + (b.R * b.A * wb)) / alpha,
				((a.G * a.A * wa) + (b.G * b.A * wb)) / alpha,
				((a.B * a.A * wa) + (b.B * b.A * wb)) / alpha,
				alpha * alphaScale
			);
			return true;
		}

		/// <summary>Splits <c>"colour 12%"</c> into the colour text and its percentage (null when absent).</summary>
		private static bool TrySplitWeighted(string text, out string color, out double? weight)
		{
			text = text.Trim();
			color = text;
			weight = null;
			if (!text.EndsWith('%'))
				return text.Length > 0;

			var cut = text.LastIndexOf(' ');
			var number = cut < 0 ? text[..^1] : text[(cut + 1)..^1];
			if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) || !double.IsFinite(w) || w < 0 || w > 100)
				return false;
			weight = w;
			color = cut < 0 ? "" : text[..cut].Trim();
			return color.Length > 0;
		}

		private static List<string> SplitTopLevel(string args)
		{
			var parts = new List<string>(3);
			var depth = 0;
			var start = 0;
			for (var i = 0; i < args.Length; i++)
			{
				if (args[i] == '(')
					depth++;
				else if (args[i] == ')')
					depth--;
				else if (args[i] == ',' && depth == 0)
				{
					parts.Add(args[start..i]);
					start = i + 1;
				}
			}

			parts.Add(args[start..]);
			return parts;
		}
	}

	private static bool TryParseLiteral(string text, out Rgba color)
	{
		color = default;
		if (text.Equals("transparent", StringComparison.OrdinalIgnoreCase))
		{
			color = new Rgba(0, 0, 0, 0);
			return true;
		}

		if (text[0] == '#')
			return TryParseHex(text.AsSpan(1), out color);

		var open = text.IndexOf('(');
		if (open > 0 && text[^1] == ')')
			return TryParseFunction(text[..open].Trim().ToLowerInvariant(), text[(open + 1)..^1], out color);

		if (NamedColors.TryGetValue(text.ToLowerInvariant(), out var hex))
			return TryParseHex(hex.AsSpan(1), out color);
		return false;
	}

	private static bool TryParseHex(ReadOnlySpan<char> hex, out Rgba color)
	{
		color = default;
		foreach (var ch in hex)
		{
			if (!Uri.IsHexDigit(ch))
				return false;
		}

		static int H(char ch) => Convert.ToInt32(ch.ToString(), 16);

		switch (hex.Length)
		{
			case 3:
			case 4:
				color = new Rgba(H(hex[0]) * 17, H(hex[1]) * 17, H(hex[2]) * 17, hex.Length == 4 ? H(hex[3]) * 17 / 255.0 : 1);
				return true;
			case 6:
			case 8:
				color = new Rgba(
					(H(hex[0]) * 16) + H(hex[1]),
					(H(hex[2]) * 16) + H(hex[3]),
					(H(hex[4]) * 16) + H(hex[5]),
					hex.Length == 8 ? ((H(hex[6]) * 16) + H(hex[7])) / 255.0 : 1
				);
				return true;
			default:
				return false;
		}
	}

	private static bool TryParseFunction(string name, string args, out Rgba color)
	{
		color = default;
		var tokens = args.Replace(",", " ").Replace("/", " ").Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
		if (tokens.Length is not (3 or 4))
			return false;

		static double Number(string token, double percentScale)
		{
			var isPercent = token.EndsWith('%');
			var raw = isPercent ? token[..^1] : token;
			if (raw.EndsWith("deg", StringComparison.Ordinal))
				raw = raw[..^3];
			if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
				throw new FormatException();
			return isPercent ? v / 100 * percentScale : v;
		}

		try
		{
			var alpha = tokens.Length == 4 ? Math.Clamp(Number(tokens[3], 1), 0, 1) : 1;
			switch (name)
			{
				case "rgb":
				case "rgba":
					color = new Rgba(Number(tokens[0], 255), Number(tokens[1], 255), Number(tokens[2], 255), alpha);
					return true;
				case "hsl":
				case "hsla":
					var h = ((Number(tokens[0], 360) % 360) + 360) % 360 / 360;
					var s = Math.Clamp(Number(tokens[1], 1) / (tokens[1].EndsWith('%') ? 1 : 100), 0, 1);
					var l = Math.Clamp(Number(tokens[2], 1) / (tokens[2].EndsWith('%') ? 1 : 100), 0, 1);
					color = FromHsl(h, s, l, alpha);
					return true;
				default:
					return false;
			}
		}
		catch (FormatException)
		{
			return false;
		}
	}

	private static Rgba FromHsl(double h, double s, double l, double a)
	{
		if (s == 0)
			return new Rgba(l * 255, l * 255, l * 255, a);
		var q = l < 0.5 ? l * (1 + s) : l + s - (l * s);
		var p = (2 * l) - q;

		static double Channel(double p, double q, double t)
		{
			if (t < 0)
				t += 1;
			if (t > 1)
				t -= 1;
			if (t < 1.0 / 6)
				return p + ((q - p) * 6 * t);
			if (t < 0.5)
				return q;
			if (t < 2.0 / 3)
				return p + ((q - p) * ((2.0 / 3) - t) * 6);
			return p;
		}

		return new Rgba(Channel(p, q, h + (1.0 / 3)) * 255, Channel(p, q, h) * 255, Channel(p, q, h - (1.0 / 3)) * 255, a);
	}

	private static readonly Dictionary<string, string> NamedColors = new(StringComparer.Ordinal)
	{
		["black"] = "#000000",
		["white"] = "#ffffff",
		["red"] = "#ff0000",
		["green"] = "#008000",
		["blue"] = "#0000ff",
		["yellow"] = "#ffff00",
		["orange"] = "#ffa500",
		["purple"] = "#800080",
		["gray"] = "#808080",
		["grey"] = "#808080",
		["silver"] = "#c0c0c0",
		["maroon"] = "#800000",
		["navy"] = "#000080",
		["teal"] = "#008080",
		["aqua"] = "#00ffff",
		["cyan"] = "#00ffff",
		["fuchsia"] = "#ff00ff",
		["magenta"] = "#ff00ff",
		["lime"] = "#00ff00",
		["olive"] = "#808000",
		["pink"] = "#ffc0cb",
		["brown"] = "#a52a2a",
		["gold"] = "#ffd700",
		["indigo"] = "#4b0082",
		["violet"] = "#ee82ee",
		["crimson"] = "#dc143c",
		["coral"] = "#ff7f50",
		["salmon"] = "#fa8072",
		["tomato"] = "#ff6347",
		["steelblue"] = "#4682b4",
		["slategray"] = "#708090",
		["slategrey"] = "#708090",
		["lightgray"] = "#d3d3d3",
		["lightgrey"] = "#d3d3d3",
		["darkgray"] = "#a9a9a9",
		["darkgrey"] = "#a9a9a9",
		["whitesmoke"] = "#f5f5f5",
	};
}
