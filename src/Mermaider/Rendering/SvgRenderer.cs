using System.Globalization;
using System.Text;
using Mermaider.Models;
using Mermaider.Text;
using Mermaider.Theming;
using static Mermaider.Rendering.RenderConstants;

namespace Mermaider.Rendering;

/// <summary>
/// Converts a <see cref="PositionedGraph"/> to an SVG string via pooled StringBuilder.
/// Pure string concatenation, no DOM.
/// </summary>
internal static class SvgRenderer
{
	/// <summary>
	/// Reads a user-supplied inline style value (from <c>style</c>/<c>classDef</c>/<c>linkStyle</c>)
	/// and escapes it for safe emission into a double-quoted SVG attribute. The output sanitizer
	/// subsequently applies the same explicit value allowlists used for every SVG attribute.
	/// </summary>
	private static string? InlineStyleValue(IReadOnlyDictionary<string, string>? style, string key) =>
		style?.GetValueOrDefault(key) is { } value ? MultilineUtils.EscapeAttr(value) : null;

	internal static string Render(PositionedGraph graph, SvgRenderContext context)
	{
		var sb = RenderToBuilder(graph, context);
		try
		{
			return sb.ToString();
		}
		finally
		{
			_ = sb.Clear();
			SharedStringBuilderPool.Instance.Return(sb);
		}
	}

	internal static StringBuilder RenderToBuilder(PositionedGraph graph, SvgRenderContext context)
	{
		var sb = SharedStringBuilderPool.Instance.Get();
		StyleBlock.AppendSvgOpenTag(
			sb,
			graph.Width,
			graph.Height,
			context.Styles.Colors,
			context.Styles.Transparent,
			context.Accessibility,
			context.DiagramType,
			graph.MinX
		);
		StyleBlock.AppendStyleBlock(sb, context.Styles);
		var ds = DesignSystem.For(context);

		var palette = context.DiagramType is DiagramType.Flowchart or DiagramType.State
			? ClusterPalette.Build(graph, context.Styles.Colors).WithTint(ds.TintStrength)
			: null;

		foreach (var group in graph.Groups)
			AppendGroupBody(sb, ds, group, palette, 0);

		var uprights = Uprights(graph.Edges.Where(e => e.Style != EdgeStyle.Invisible).Select(e => e.Points));
		foreach (var edge in graph.Edges)
		{
			if (edge.Style != EdgeStyle.Invisible)
				AppendEdge(sb, ds, edge, context.EdgeRadius, uprights);
		}

		foreach (var group in graph.Groups)
			AppendGroupHeader(sb, ds, group, palette, graph.Edges);

		foreach (var edge in graph.Edges)
		{
			if (edge.Style != EdgeStyle.Invisible && edge.Label is not null)
				AppendEdgeLabel(sb, ds, edge);
		}

		foreach (var node in graph.Nodes)
			AppendNode(sb, ds, node, context.Styles.Strict, palette);

		foreach (var note in graph.Notes)
			ds.AppendNote(sb, note.X, note.Y, note.Width, note.Height, note.Text, note.LineFrom, note.LineTo);

		ds.Close(sb);
		return sb;
	}

	// ========================================================================
	// Group rendering
	// ========================================================================

	private static ColorFamily GroupFamily(DesignSystem ds, PositionedGroup group, ClusterPalette? palette) => palette?.GroupFamily(group.Id) ?? ds.Neutral;

	private static void AppendGroupBody(StringBuilder sb, DesignSystem ds, PositionedGroup group, ClusterPalette? palette, int depth)
	{
		var family = GroupFamily(ds, group, palette);
		var inlineFill = InlineStyleValue(group.InlineStyle, "fill");
		var inlineStroke = InlineStyleValue(group.InlineStyle, "stroke");
		var dataAttrs = new StringBuilder("data-id=\"");
		MultilineUtils.AppendEscapedAttr(dataAttrs, group.Id.AsSpan());
		_ = dataAttrs.Append("\" data-label=\"");
		MultilineUtils.AppendEscapedAttr(dataAttrs, group.Label.AsSpan());
		_ = dataAttrs.Append('"');

		if (inlineFill is null && inlineStroke is null)
		{
			ds.AppendContainerBody(sb, group.X, group.Y, group.Width, group.Height, family, depth, "subgraph", dataAttrs.ToString());
		}
		else
		{
			// author styling (non-strict): honour fill / stroke on a plain container box
			var r = DesignSystem.Num(ds.Spec.ContainerRadius);
			var sw = InlineStyleValue(group.InlineStyle, "stroke-width") ?? "1";
			_ = sb
				.Append("\n<g class=\"subgraph\" ")
				.Append(dataAttrs)
				.Append(">\n  <rect x=\"")
				.Append(group.X)
				.Append("\" y=\"")
				.Append(group.Y)
				.Append("\" width=\"")
				.Append(group.Width)
				.Append("\" height=\"")
				.Append(group.Height)
				.Append("\" rx=\"")
				.Append(r)
				.Append("\" ry=\"")
				.Append(r)
				.Append("\" fill=\"")
				.Append(inlineFill ?? family.Tint(depth))
				.Append("\" stroke=\"")
				.Append(inlineStroke ?? family.Edge)
				.Append("\" stroke-width=\"")
				.Append(sw)
				.Append("\" />\n</g>");
		}

		foreach (var child in group.Children)
			AppendGroupBody(sb, ds, child, palette, depth + 1);
	}

	private static void AppendGroupHeader(
		StringBuilder sb,
		DesignSystem ds,
		PositionedGroup group,
		ClusterPalette? palette,
		IReadOnlyList<PositionedEdge> edges
	)
	{
		var x = TitleLeft(group, edges);
		var family = GroupFamily(ds, group, palette);
		if (InlineStyleValue(group.InlineStyle, "stroke") is { } stroke)
		{
			_ = sb.Append('\n');
			MultilineUtils.AppendMultilineText(
				sb,
				group.Label,
				x + 12,
				group.Y + (DesignSystem.StripHeight / 2),
				DesignSystem.Px(TypeRole.Subheading),
				ds.TextAttributes(TypeRole.Subheading, stroke, anchor: "start")
			);
		}
		else
		{
			ds.AppendContainerHeader(sb, x, group.Y, group.X + group.Width - x, group.Label, family);
		}

		foreach (var child in group.Children)
			AppendGroupHeader(sb, ds, child, palette, edges);
	}

	/// <summary>
	/// Where a group's title starts. It moves to the right end of the header when a line runs through its usual place and that
	/// end is clear.
	/// </summary>
	internal static double TitleLeft(PositionedGroup group, IReadOnlyList<PositionedEdge> edges)
	{
		var span = Sugiyama.Internal.FlowEdgeRouter.TitleWidth(group.Label, group.Width);
		var atEnd = group.X + group.Width - span;
		return atEnd > group.X && RunsThrough(edges, group.X, group.Y, span) && !RunsThrough(edges, atEnd, group.Y, span) ? atEnd : group.X;
	}

	private static bool RunsThrough(IReadOnlyList<PositionedEdge> edges, double x, double y, double width)
	{
		foreach (var edge in edges)
		{
			if (edge.Style == EdgeStyle.Invisible)
				continue;
			for (var i = 1; i < edge.Points.Count; i++)
			{
				var (a, b) = (edge.Points[i - 1], edge.Points[i]);
				if (Math.Max(a.X, b.X) > x + 2 && Math.Min(a.X, b.X) < x + width && Math.Max(a.Y, b.Y) > y + 2 && Math.Min(a.Y, b.Y) < y + 28)
					return true;
			}
		}

		return false;
	}

	// ========================================================================
	// Edge rendering
	// ========================================================================

	private static void AppendEdge(StringBuilder sb, DesignSystem ds, PositionedEdge edge, double cornerRadius, List<Upright> uprights)
	{
		if (edge.Points.Count < 2)
			return;

		var inlineStroke = InlineStyleValue(edge.InlineStyle, "stroke");
		var inlineStrokeWidth = InlineStyleValue(edge.InlineStyle, "stroke-width");
		var inlineDashArray = InlineStyleValue(edge.InlineStyle, "stroke-dasharray");

		var dashArray = inlineDashArray is not null
			? $" stroke-dasharray=\"{inlineDashArray}\""
			: edge.Style == EdgeStyle.Dotted ? $" stroke-dasharray=\"{DesignSystem.DashArray}\"" : "";

		var strokeWidth = inlineStrokeWidth ?? (edge.Style == EdgeStyle.Thick ? ds.ThickEdgeWidth : ds.EdgeWidth);

		_ = sb.Append("\n<path class=\"edge\" data-from=\"");
		MultilineUtils.AppendEscapedAttr(sb, edge.Source.AsSpan());
		_ = sb.Append("\" data-to=\"");
		MultilineUtils.AppendEscapedAttr(sb, edge.Target.AsSpan());
		_ = sb.Append("\" data-style=\"").Append(edge.Style.ToLower());
		_ = sb.Append("\" data-arrow-start=\"").Append(edge.HasArrowStart ? "true" : "false");
		_ = sb.Append("\" data-arrow-end=\"").Append(edge.HasArrowEnd ? "true" : "false");
		_ = sb.Append('"');

		if (edge.Label is not null)
		{
			_ = sb.Append(" data-label=\"");
			MultilineUtils.AppendEscapedAttr(sb, edge.Label.AsSpan());
			_ = sb.Append('"');
		}

		_ = sb.Append(" d=\"");
		if (IsOrthogonal(edge.Points))
			BuildOrthogonalPath(sb, edge.Points, cornerRadius, uprights);
		else
			BuildRoundedPath(sb, edge.Points, cornerRadius);
		_ = sb
			.Append("\" fill=\"none\" stroke=\"")
			.Append(inlineStroke ?? DesignSystem.EdgeColor)
			.Append("\" stroke-width=\"")
			.Append(strokeWidth)
			.Append('"')
			.Append(dashArray);

		if (edge.HasArrowEnd)
			_ = sb.Append(" marker-end=\"").Append(ds.Marker(MarkerShape.Arrow)).Append('"');
		if (edge.HasArrowStart)
			_ = sb.Append(" marker-start=\"").Append(ds.Marker(MarkerShape.Arrow, atStart: true)).Append('"');

		_ = sb.Append(" />");
	}

	private const double OrthogonalTolerance = 0.5;

	internal static bool IsOrthogonal(IReadOnlyList<Point> pts)
	{
		for (var i = 1; i < pts.Count; i++)
		{
			if (Heading(pts[i].X - pts[i - 1].X) != 0 && Heading(pts[i].Y - pts[i - 1].Y) != 0)
				return false;
		}
		return true;
	}

	/// <summary>Axis-aligned polyline with uniformly rounded corners; no bezier S-curves, so every edge shares one visual style.</summary>
	internal static void BuildOrthogonalPath(StringBuilder sb, IReadOnlyList<Point> points, double radius, List<Upright>? uprights = null)
	{
		if (points.Count < 2)
			return;
		var p0 = points[0];
		_ = sb.Append('M').Append(p0.X).Append(',').Append(p0.Y);
		var from = p0;
		for (var i = 1; i < points.Count - 1; i++)
		{
			var prev = points[i - 1];
			var cur = points[i];
			var next = points[i + 1];
			var inDx = Heading(cur.X - prev.X);
			var inDy = Heading(cur.Y - prev.Y);
			var outDx = Heading(next.X - cur.X);
			var outDy = Heading(next.Y - cur.Y);
			if (inDx == outDx && inDy == outDy)
				continue; // collinear point
			var inLen = Math.Abs(cur.X - prev.X) + Math.Abs(cur.Y - prev.Y);
			var outLen = Math.Abs(next.X - cur.X) + Math.Abs(next.Y - cur.Y);
			var r = Math.Min(radius, Math.Min(inLen, outLen) / 2);
			AppendHops(sb, from, new Point(cur.X - (inDx * Math.Max(0, r)), cur.Y - (inDy * Math.Max(0, r))), uprights);
			from = new Point(cur.X + (outDx * Math.Max(0, r)), cur.Y + (outDy * Math.Max(0, r)));
			if (r < 0.5)
			{
				_ = sb.Append(" L").Append(cur.X).Append(',').Append(cur.Y);
				continue;
			}
			_ = sb
				.Append(" L")
				.Append(cur.X - (inDx * r))
				.Append(',')
				.Append(cur.Y - (inDy * r))
				.Append(" Q")
				.Append(cur.X)
				.Append(',')
				.Append(cur.Y)
				.Append(' ')
				.Append(cur.X + (outDx * r))
				.Append(',')
				.Append(cur.Y + (outDy * r));
		}
		var last = points[^1];
		AppendHops(sb, from, last, uprights);
		_ = sb.Append(" L").Append(last.X).Append(',').Append(last.Y);
	}

	/// <summary>The direction of <paramref name="delta"/> along one axis: -1, 0 or 1. A difference within the tolerance is a rounding error, not a direction.</summary>
	internal static int Heading(double delta) => Math.Abs(delta) > OrthogonalTolerance ? Math.Sign(delta) : 0;

	/// <summary>A vertical run of some edge, which a horizontal run passing through it hops over.</summary>
	internal readonly record struct Upright(double X, double Top, double Bottom);

	private const double HopRadius = 5;
	private const double SmallestHop = 2.5;

	internal static List<Upright> Uprights(IEnumerable<IReadOnlyList<Point>> lines)
	{
		var list = new List<Upright>();
		foreach (var points in lines)
		{
			for (var i = 1; i < points.Count; i++)
			{
				var (a, b) = (points[i - 1], points[i]);
				if (Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) > 0.5)
					list.Add(new Upright(a.X, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));
			}
		}

		return list;
	}

	// The little bridge mermaid.js draws where one line passes over another, so a crossing does not read as a junction. Only a
	// horizontal run hops. Close to its own corner the bridge shrinks to what fits.
	internal static void AppendHops(StringBuilder sb, Point from, Point to, List<Upright>? uprights)
	{
		if (uprights is null || Math.Abs(from.Y - to.Y) > 0.5 || Math.Abs(to.X - from.X) < SmallestHop * 2)
			return;

		var y = from.Y;
		var lo = Math.Min(from.X, to.X);
		var hi = Math.Max(from.X, to.X);
		var heading = Math.Sign(to.X - from.X);
		var drawnTo = from.X;
		var crossed = uprights.Where(u => u.X > lo && u.X < hi && y > u.Top + 0.5 && y < u.Bottom - 0.5).Select(u => u.X).OrderBy(x => x * heading);
		foreach (var x in crossed)
		{
			// lines bunched closer than a bridge share one
			var radius = Math.Min(HopRadius, Math.Min((x - drawnTo) * heading, (to.X - x) * heading));
			if (radius < SmallestHop)
				continue;
			drawnTo = x + (heading * radius);
			_ = sb
				.Append(" L")
				.Append(x - (heading * radius))
				.Append(',')
				.Append(y)
				.Append(" A")
				.Append(radius)
				.Append(',')
				.Append(radius)
				.Append(heading > 0 ? " 0 0 1 " : " 0 0 0 ")
				.Append(x + (heading * radius))
				.Append(',')
				.Append(y);
		}
	}

	internal static void BuildRoundedPath(StringBuilder sb, IReadOnlyList<Point> points, double radius)
	{
		if (points.Count < 2)
			return;

		// 4-point Z/S-bend cross-column edge: render as a smooth cubic bezier so that
		// crossing edges (e.g. E→H and F→G) appear as curves that cross cleanly in the
		// middle, matching mermaid.js visual style instead of two parallel horizontal bars.
		if (points.Count == 4)
		{
			var x0 = points[0].X;
			var y0 = points[0].Y;
			var x1 = points[1].X;
			var y1 = points[1].Y;
			var x2 = points[2].X;
			var y2 = points[2].Y;
			var x3 = points[3].X;
			var y3 = points[3].Y;
			var isVerticalZBend = Math.Abs(x0 - x1) < 3.0 && Math.Abs(y1 - y2) < 3.0 && Math.Abs(x2 - x3) < 3.0 && Math.Abs(x0 - x2) > 3.0;
			if (isVerticalZBend)
			{
				var ym = (y0 + y3) / 2.0;
				_ = sb
					.Append('M')
					.Append(x0)
					.Append(',')
					.Append(y0)
					.Append(" C")
					.Append(x0)
					.Append(',')
					.Append(ym)
					.Append(' ')
					.Append(x3)
					.Append(',')
					.Append(ym)
					.Append(' ')
					.Append(x3)
					.Append(',')
					.Append(y3);
				return;
			}
			// Only apply to downward-going cross-column paths (y increases = forward edges
			// in TD/subgraph) with distinct source and target X (degenerate when x0==x3).
			var isHorizontalZBend = Math.Abs(y0 - y1) < 1.0 && Math.Abs(x1 - x2) < 1.0 && Math.Abs(y2 - y3) < 1.0 && y2 > y0 + 1.0 && Math.Abs(x0 - x3) > 1.0;
			if (isHorizontalZBend)
			{
				var xm = (x0 + x3) / 2.0;
				_ = sb
					.Append('M')
					.Append(x0)
					.Append(',')
					.Append(y0)
					.Append(" C")
					.Append(xm)
					.Append(',')
					.Append(y0)
					.Append(' ')
					.Append(xm)
					.Append(',')
					.Append(y3)
					.Append(' ')
					.Append(x3)
					.Append(',')
					.Append(y3);
				return;
			}
		}

		_ = sb.Append('M').Append(points[0].X).Append(',').Append(points[0].Y);

		if (points.Count == 2)
		{
			_ = sb.Append(" L").Append(points[1].X).Append(',').Append(points[1].Y);
			return;
		}

		for (var i = 1; i < points.Count - 1; i++)
		{
			var prev = points[i - 1];
			var curr = points[i];
			var next = points[i + 1];

			var dx1 = curr.X - prev.X;
			var dy1 = curr.Y - prev.Y;
			var len1 = Math.Sqrt((dx1 * dx1) + (dy1 * dy1));

			var dx2 = next.X - curr.X;
			var dy2 = next.Y - curr.Y;
			var len2 = Math.Sqrt((dx2 * dx2) + (dy2 * dy2));

			if (len1 < 0.1 || len2 < 0.1)
			{
				_ = sb.Append(" L").Append(curr.X).Append(',').Append(curr.Y);
				continue;
			}

			// Skip rounded corner when segments are collinear (cross product ≈ 0 means
			// virtual-node waypoints on straight lines don't emit spurious Q commands).
			var cross = (dx1 * dy2) - (dy1 * dx2);
			if (Math.Abs(cross) < 0.1)
				continue;

			var r = Math.Min(radius, Math.Min(len1 / 2, len2 / 2));

			if (r < 0.1)
			{
				_ = sb.Append(" L").Append(curr.X).Append(',').Append(curr.Y);
				continue;
			}

			var startX = curr.X - (dx1 / len1 * r);
			var startY = curr.Y - (dy1 / len1 * r);
			var endX = curr.X + (dx2 / len2 * r);
			var endY = curr.Y + (dy2 / len2 * r);

			_ = sb.Append(" L").Append(startX).Append(',').Append(startY);
			_ = sb.Append(" Q").Append(curr.X).Append(',').Append(curr.Y).Append(' ').Append(endX).Append(',').Append(endY);
		}

		_ = sb.Append(" L").Append(points[^1].X).Append(',').Append(points[^1].Y);
	}

	private static void AppendEdgeLabel(StringBuilder sb, DesignSystem ds, PositionedEdge edge)
	{
		var mid = edge.LabelPosition ?? VisualLanguage.PathMidpoint(edge.Points);
		var label = edge.Label!;

		_ = sb.Append("\n<g class=\"edge-label\" data-from=\"");
		MultilineUtils.AppendEscapedAttr(sb, edge.Source.AsSpan());
		_ = sb.Append("\" data-to=\"");
		MultilineUtils.AppendEscapedAttr(sb, edge.Target.AsSpan());
		_ = sb.Append("\" data-label=\"");
		MultilineUtils.AppendEscapedAttr(sb, label.AsSpan());
		_ = sb.Append("\">\n  ");
		ds.AppendEdgeLabel(sb, mid.X, mid.Y, label, InlineStyleValue(edge.InlineStyle, "color"));
		_ = sb.Append("\n</g>");
	}

	// ========================================================================
	// Node rendering
	// ========================================================================

	private static void AppendNode(StringBuilder sb, DesignSystem ds, PositionedNode node, StrictStylingOptions? strict = null, ClusterPalette? palette = null)
	{
		_ = sb.Append("\n<g class=\"node");
		if (node.CssClassName is not null)
		{
			var isExternal = strict?.AllowedClasses.Any(c => c.Name == node.CssClassName && c.IsExternal) ?? false;
			_ = sb.Append(isExternal ? " " : " cls-").Append(node.CssClassName);
		}
		_ = sb.Append("\" data-id=\"");
		MultilineUtils.AppendEscapedAttr(sb, node.Id.AsSpan());
		_ = sb.Append("\" data-label=\"");
		MultilineUtils.AppendEscapedAttr(sb, node.Label.AsSpan());
		_ = sb.Append("\" data-shape=\"").Append(node.Shape.ToLower()).Append("\">\n  ");

		AppendNodeShape(sb, ds, node, palette);
		_ = sb.Append("\n  ");
		AppendNodeLabel(sb, ds, node);
		_ = sb.Append("\n</g>");
	}

	/// <summary>
	/// The family a node is painted in: semantic role class &gt; shape meaning (decision = accent, terminal / data store =
	/// neutral) &gt; cluster colour &gt; neutral.
	/// </summary>
	private static ColorFamily NodeFamily(DesignSystem ds, PositionedNode node, ClusterPalette? palette)
	{
		if (palette is null)
			return ds.Neutral;
		if (ds.RoleByName(node.SemanticRole) is { } role)
			return role;
		if (VisualLanguage.ShapeFamily(node.Shape, ds.TintStrength) is { } shape)
			return shape;
		return palette.Has(node.Id) ? palette.Family(node.Id) : ds.Neutral;
	}

	private static void AppendNodeShape(StringBuilder sb, DesignSystem ds, PositionedNode node, ClusterPalette? palette)
	{
		var (x, y, w, h) = (node.X, node.Y, node.Width, node.Height);
		var family = NodeFamily(ds, node, palette);
		// user style / classDef (non-strict) win over the family
		var fill = InlineStyleValue(node.InlineStyle, "fill") ?? ds.NodeFill(family);
		var stroke = InlineStyleValue(node.InlineStyle, "stroke") ?? ds.NodeStroke(family);
		var terminal = palette is not null && node.Shape == NodeShape.Stadium && node.SemanticRole is null;
		var sw = InlineStyleValue(node.InlineStyle, "stroke-width") ?? (terminal ? ds.TerminalStrokeWidth : ds.NodeStrokeWidth);
		var radius = ds.Spec.NodeRadius;

		switch (node.Shape)
		{
			case NodeShape.Rectangle:
				AppendRect(sb, x, y, w, h, DesignSystem.Num(radius), fill, stroke, sw);
				break;
			case NodeShape.Rounded:
				AppendRect(sb, x, y, w, h, DesignSystem.Num(Math.Min(radius + 6, h / 2)), fill, stroke, sw);
				break;
			case NodeShape.Stadium:
				AppendRect(sb, x, y, w, h, (h / 2).ToString(CultureInfo.InvariantCulture), fill, stroke, sw);
				break;
			case NodeShape.Diamond:
				AppendDiamond(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Circle:
				AppendCircle(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.DoubleCircle:
				AppendDoubleCircle(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Subroutine:
				AppendSubroutine(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Hexagon:
				AppendHexagon(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Cylinder:
				AppendCylinder(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Asymmetric:
				AppendAsymmetric(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Trapezoid:
				AppendTrapezoid(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.Parallelogram:
				AppendParallelogram(sb, x, y, w, h, fill, stroke, sw, leansRight: true);
				break;
			case NodeShape.ParallelogramAlt:
				AppendParallelogram(sb, x, y, w, h, fill, stroke, sw, leansRight: false);
				break;
			case NodeShape.TrapezoidAlt:
				AppendTrapezoidAlt(sb, x, y, w, h, fill, stroke, sw);
				break;
			case NodeShape.StateStart:
				ds.AppendTerminal(sb, x + (w / 2), y + (h / 2), (Math.Min(w, h) / 2) - 2, end: false);
				break;
			case NodeShape.StateEnd:
				ds.AppendTerminal(sb, x + (w / 2), y + (h / 2), (Math.Min(w, h) / 2) - 2, end: true);
				break;
			case NodeShape.ForkJoin:
				AppendForkJoin(sb, x, y, w, h);
				break;
		}
	}

	private static void AppendRect(StringBuilder sb, double x, double y, double w, double h, string rx, string fill, string stroke, string sw) =>
		sb
			.Append("<rect x=\"")
			.Append(x)
			.Append("\" y=\"")
			.Append(y)
			.Append("\" width=\"")
			.Append(w)
			.Append("\" height=\"")
			.Append(h)
			.Append("\" rx=\"")
			.Append(rx)
			.Append("\" ry=\"")
			.Append(rx)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");

	private static void AppendDiamond(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		var cx = x + (w / 2);
		var cy = y + (h / 2);
		var hw = w / 2;
		var hh = h / 2;
		_ = sb
			.Append("<polygon points=\"")
			.Append(cx)
			.Append(',')
			.Append(cy - hh)
			.Append(' ')
			.Append(cx + hw)
			.Append(',')
			.Append(cy)
			.Append(' ')
			.Append(cx)
			.Append(',')
			.Append(cy + hh)
			.Append(' ')
			.Append(cx - hw)
			.Append(',')
			.Append(cy)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendCircle(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		var cx = x + (w / 2);
		var cy = y + (h / 2);
		var r = Math.Min(w, h) / 2;
		_ = sb
			.Append("<circle cx=\"")
			.Append(cx)
			.Append("\" cy=\"")
			.Append(cy)
			.Append("\" r=\"")
			.Append(r)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendDoubleCircle(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		var cx = x + (w / 2);
		var cy = y + (h / 2);
		var outerR = Math.Min(w, h) / 2;
		var innerR = outerR - 5;
		_ = sb
			.Append("<circle cx=\"")
			.Append(cx)
			.Append("\" cy=\"")
			.Append(cy)
			.Append("\" r=\"")
			.Append(outerR)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />\n");
		_ = sb
			.Append("<circle cx=\"")
			.Append(cx)
			.Append("\" cy=\"")
			.Append(cy)
			.Append("\" r=\"")
			.Append(innerR)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendSubroutine(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		const int inset = 8;
		AppendRect(sb, x, y, w, h, rx: Radii.Rectangle.ToString(CultureInfo.InvariantCulture), fill, stroke, sw);
		_ = sb
			.Append("\n<line x1=\"")
			.Append(x + inset)
			.Append("\" y1=\"")
			.Append(y)
			.Append("\" x2=\"")
			.Append(x + inset)
			.Append("\" y2=\"")
			.Append(y + h)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />\n");
		_ = sb
			.Append("<line x1=\"")
			.Append(x + w - inset)
			.Append("\" y1=\"")
			.Append(y)
			.Append("\" x2=\"")
			.Append(x + w - inset)
			.Append("\" y2=\"")
			.Append(y + h)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendHexagon(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		var inset = h / 4;
		_ = sb
			.Append("<polygon points=\"")
			.Append(x + inset)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w - inset)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w)
			.Append(',')
			.Append(y + (h / 2))
			.Append(' ')
			.Append(x + w - inset)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(x + inset)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(x)
			.Append(',')
			.Append(y + (h / 2))
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendCylinder(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		const int ry = 7;
		var cx = x + (w / 2);
		var bodyTop = y + ry;
		var bodyH = h - (2 * ry);

		_ = sb
			.Append("<rect x=\"")
			.Append(x)
			.Append("\" y=\"")
			.Append(bodyTop)
			.Append("\" width=\"")
			.Append(w)
			.Append("\" height=\"")
			.Append(bodyH)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"none\" />\n");
		_ = sb
			.Append("<line x1=\"")
			.Append(x)
			.Append("\" y1=\"")
			.Append(bodyTop)
			.Append("\" x2=\"")
			.Append(x)
			.Append("\" y2=\"")
			.Append(bodyTop + bodyH)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />\n");
		_ = sb
			.Append("<line x1=\"")
			.Append(x + w)
			.Append("\" y1=\"")
			.Append(bodyTop)
			.Append("\" x2=\"")
			.Append(x + w)
			.Append("\" y2=\"")
			.Append(bodyTop + bodyH)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />\n");
		_ = sb
			.Append("<ellipse cx=\"")
			.Append(cx)
			.Append("\" cy=\"")
			.Append(y + h - ry)
			.Append("\" rx=\"")
			.Append(w / 2)
			.Append("\" ry=\"")
			.Append(ry)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />\n");
		_ = sb
			.Append("<ellipse cx=\"")
			.Append(cx)
			.Append("\" cy=\"")
			.Append(bodyTop)
			.Append("\" rx=\"")
			.Append(w / 2)
			.Append("\" ry=\"")
			.Append(ry)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendAsymmetric(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		const int indent = 12;
		_ = sb
			.Append("<polygon points=\"")
			.Append(x + indent)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(x + indent)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(x)
			.Append(',')
			.Append(y + (h / 2))
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendTrapezoid(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		var inset = w * 0.15;
		_ = sb
			.Append("<polygon points=\"")
			.Append(x + inset)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w - inset)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(x)
			.Append(',')
			.Append(y + h)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendTrapezoidAlt(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw)
	{
		var inset = w * 0.15;
		_ = sb
			.Append("<polygon points=\"")
			.Append(x)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(x + w - inset)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(x + inset)
			.Append(',')
			.Append(y + h)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	/// <summary>A rectangle sheared along the x axis: <c>[/text/]</c> leans right, <c>[\text\]</c> leans left.</summary>
	private static void AppendParallelogram(StringBuilder sb, double x, double y, double w, double h, string fill, string stroke, string sw, bool leansRight)
	{
		var lean = w * 0.15;
		var (topLeft, topRight, bottomRight, bottomLeft) = leansRight ? (x + lean, x + w, x + w - lean, x) : (x, x + w - lean, x + w, x + lean);
		_ = sb
			.Append("<polygon points=\"")
			.Append(topLeft)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(topRight)
			.Append(',')
			.Append(y)
			.Append(' ')
			.Append(bottomRight)
			.Append(',')
			.Append(y + h)
			.Append(' ')
			.Append(bottomLeft)
			.Append(',')
			.Append(y + h)
			.Append("\" fill=\"")
			.Append(fill)
			.Append("\" stroke=\"")
			.Append(stroke)
			.Append("\" stroke-width=\"")
			.Append(sw)
			.Append("\" />");
	}

	private static void AppendForkJoin(StringBuilder sb, double x, double y, double w, double h) =>
		_ = sb
			.Append("<rect x=\"")
			.Append(x)
			.Append("\" y=\"")
			.Append(y)
			.Append("\" width=\"")
			.Append(w)
			.Append("\" height=\"")
			.Append(h)
			.Append("\" rx=\"2\" ry=\"2\" fill=\"var(--_line-strong)\" stroke=\"none\" />");

	private static void AppendNodeLabel(StringBuilder sb, DesignSystem ds, PositionedNode node)
	{
		if (node.Shape is NodeShape.StateStart or NodeShape.StateEnd or NodeShape.ForkJoin && string.IsNullOrEmpty(node.Label))
			return;

		var cx = node.X + (node.Width / 2);
		var cy = node.Y + (node.Height / 2);
		var textColor = InlineStyleValue(node.InlineStyle, "color") ?? "var(--_text)";

		if (node.IsMarkdown)
			AppendMarkdownLabel(sb, node.Label, cx, cy, FontSizes.NodeLabel, FsVar.S, textColor);
		else
			ds.AppendText(sb, node.Label, cx, cy, TypeRole.Label, textColor);
	}

	private static void AppendMarkdownLabel(StringBuilder sb, string label, double cx, double cy, int fontSizePx, string fontSizeVar, string fill)
	{
		var lines = label.Split('\n');
		var lineHeight = fontSizePx * 1.3;
		var totalHeight = lines.Length * lineHeight;
		var startY = cy - (totalHeight / 2) + (lineHeight / 2);

		_ = sb.Append("<text text-anchor=\"middle\" font-size=\"").Append(fontSizeVar).Append("\" fill=\"").Append(fill).Append("\">");

		var inBold = false;
		var inItalic = false;

		for (var li = 0; li < lines.Length; li++)
		{
			var line = lines[li];
			var y = startY + (li * lineHeight);

			_ = sb.Append("<tspan x=\"").Append(cx).Append("\" y=\"").Append(y).Append("\" dy=\"").Append(TextBaselineShift).Append("\">");

			if (inBold)
				_ = sb.Append("<tspan font-weight=\"bold\">");
			if (inItalic)
				_ = sb.Append("<tspan font-style=\"italic\">");

			var pos = 0;
			while (pos < line.Length)
			{
				if (pos + 1 < line.Length && line[pos] == '*' && line[pos + 1] == '*')
				{
					if (inBold)
					{
						_ = sb.Append("</tspan>");
						inBold = false;
						pos += 2;
						continue;
					}

					var end = line.IndexOf("**", pos + 2, StringComparison.Ordinal);
					if (end > 0)
					{
						_ = sb.Append("<tspan font-weight=\"bold\">");
						MultilineUtils.AppendEscapedXml(sb, line.AsSpan(pos + 2, end - pos - 2));
						_ = sb.Append("</tspan>");
						pos = end + 2;
					}
					else
					{
						_ = sb.Append("<tspan font-weight=\"bold\">");
						MultilineUtils.AppendEscapedXml(sb, line.AsSpan(pos + 2));
						inBold = true;
						pos = line.Length;
					}
					continue;
				}

				if (line[pos] == '*')
				{
					if (inItalic)
					{
						_ = sb.Append("</tspan>");
						inItalic = false;
						pos++;
						continue;
					}

					var end = line.IndexOf('*', pos + 1);
					if (end > 0)
					{
						_ = sb.Append("<tspan font-style=\"italic\">");
						MultilineUtils.AppendEscapedXml(sb, line.AsSpan(pos + 1, end - pos - 1));
						_ = sb.Append("</tspan>");
						pos = end + 1;
					}
					else
					{
						_ = sb.Append("<tspan font-style=\"italic\">");
						MultilineUtils.AppendEscapedXml(sb, line.AsSpan(pos + 1));
						inItalic = true;
						pos = line.Length;
					}
					continue;
				}

				var next = line.IndexOf('*', pos);
				var segment = next < 0 ? line.AsSpan(pos) : line.AsSpan(pos, next - pos);
				MultilineUtils.AppendEscapedXml(sb, segment);
				pos += segment.Length;
			}

			if (inItalic)
				_ = sb.Append("</tspan>");
			if (inBold)
				_ = sb.Append("</tspan>");

			_ = sb.Append("</tspan>");
		}

		if (inBold)
			inBold = false;
		if (inItalic)
			inItalic = false;

		_ = sb.Append("</text>");
	}
}
