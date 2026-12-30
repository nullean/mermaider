using Mermaider.Models;
using Sugiyama;

namespace Mermaider.Layout.Dagre;

/// <summary>
/// Layout provider that lays out flowcharts and state diagrams with subgraphs as mermaid's <c>layout: dagre</c> does: one
/// ranking over every node, each subgraph kept as one block in every layer it spans, and the boxes fitted to their members.
/// A subgraph whose members are far apart in the flow becomes a tall (or wide) box beside the others.
/// <para>
/// Graphs without subgraphs, class and ER diagrams are laid out as by the built-in engine.
/// </para>
/// <para>
/// Per-call: <c>new RenderOptions { LayoutProvider = new DagreLayoutProvider() }</c>
/// </para>
/// <para>
/// Register globally: <c>MermaidRenderer.SetLayoutProvider(new DagreLayoutProvider());</c>
/// </para>
/// </summary>
public sealed class DagreLayoutProvider : IGraphLayoutProvider
{
	public PositionedGraph LayoutFlowchart(MermaidGraph graph, RenderOptions? options = null, StrictStylingOptions? strict = null) =>
		LightweightLayoutEngine.Layout(graph, options, strict, compoundLayout: CompoundLayoutMode.Flat);

	public PositionedClassDiagram LayoutClass(ClassDiagram diagram) => DefaultLayoutProvider.Instance.LayoutClass(diagram);

	public PositionedErDiagram LayoutEr(ErDiagram diagram) => DefaultLayoutProvider.Instance.LayoutEr(diagram);
}
