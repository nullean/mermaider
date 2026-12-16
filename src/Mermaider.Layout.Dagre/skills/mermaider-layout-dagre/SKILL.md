---
name: mermaider-layout-dagre
description: >-
  Use when a Mermaider user needs flowcharts or state diagrams with subgraphs laid out as mermaid's `layout: dagre`
  lays them out. Mermaider.Layout.Dagre is an IGraphLayoutProvider that ranks every node in one pass and fits each
  subgraph to its members.
---

# Mermaider.Layout.Dagre

`using Mermaider; using Mermaider.Layout.Dagre;` Use it when the diagrams are written for mermaid with
`layout: dagre`. Without subgraphs, the output is the same as the built-in engine's.

## The calls you need

```csharp
// one render
var svg = MermaidRenderer.RenderSvg(source, new RenderOptions { LayoutProvider = new DagreLayoutProvider() });

// every render in the process
var builtIn = MermaidRenderer.LayoutProvider;   // keep it: there is no public way to get the default back
MermaidRenderer.SetLayoutProvider(new DagreLayoutProvider());
// ...
MermaidRenderer.SetLayoutProvider(builtIn);
```

`RenderOptions` lives in `Mermaider.Models`.

## Gotchas

- Prefer the per-call `RenderOptions.LayoutProvider`. `SetLayoutProvider` is global and affects every caller,
  tests running in parallel included.
- The provider does not read `layout:` from the frontmatter or the init directive. To follow the diagram, read it
  yourself and choose the provider.
- It changes flowcharts and state diagrams with subgraphs only. Class and ER diagrams use the built-in engine.
- The render pipeline gives custom providers no cancellation token and no node cap, as for any custom provider.
- The provider is stateless; one instance can be shared.

Docs: https://mermaider.nullean.net