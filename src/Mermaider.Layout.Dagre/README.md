# Mermaider.Layout.Dagre

![Mermaider](https://raw.githubusercontent.com/nullean/mermaider/main/docs/images/png/mermaider-mark-180.png)

An optional layout provider for [Mermaider](https://github.com/nullean/mermaider) that lays out flowcharts and state
diagrams with subgraphs as mermaid's `layout: dagre` does.

## Install

```sh
dotnet add package Mermaider.Layout.Dagre
```

## Quick start

```csharp
using Mermaider;
using Mermaider.Layout.Dagre;

// Per-call:
var svg = MermaidRenderer.RenderSvg(input, new RenderOptions
{
    LayoutProvider = new DagreLayoutProvider(),
});

// Or register globally:
MermaidRenderer.SetLayoutProvider(new DagreLayoutProvider());
```

## When to use this

The built-in engine lays out each subgraph on its own and places it as one box in its parent's layers, as mermaid's
default (ELK) layout does. Use this provider when your diagrams are drawn by mermaid with `layout: dagre` and the
SVG must keep that shape:

- **One ranking over every node.** A node sits in the layer the flow gives it, whatever subgraph holds it.
- **Subgraphs fitted to their members.** A subgraph whose members are far apart in the flow becomes a tall (or wide)
  box beside the others, instead of a row.

Graphs without subgraphs, class and ER diagrams are laid out exactly as by the built-in engine.

The provider does not read `layout:` from the diagram's frontmatter: the caller chooses the provider.

## Learn more

- Documentation: https://mermaider.nullean.net/layout
- Source and issues: https://github.com/nullean/mermaider
