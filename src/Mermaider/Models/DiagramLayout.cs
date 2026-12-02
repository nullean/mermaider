namespace Mermaider.Models;

/// <summary>Layout of flowcharts and state diagrams with subgraphs, as mermaid's <c>layout</c> option.</summary>
public enum DiagramLayout
{
	/// <summary>Mermaider's layout: each subgraph is laid out on its own and placed as one box.</summary>
	Default,

	/// <summary>
	/// As mermaid's <c>layout: dagre</c> (mermaid 11's default): one ranking over every node, so a subgraph whose members are far
	/// apart in the flow becomes a tall box beside the others.
	/// </summary>
	Dagre,
}
