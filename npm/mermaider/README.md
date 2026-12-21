# @nullean/mermaider

Mermaider renders [Mermaid](https://mermaid.js.org/) diagrams to SVG, or draws them as text, from the command line. This
package installs the native `mermaider` binary. It needs no .NET runtime and no browser.

```sh
npx @nullean/mermaider --version
npm install -g @nullean/mermaider   # then use `mermaider`
echo 'graph TD; A --> B' | mermaider > diagram.svg
```

The command is `mermaider`. The .NET tool `Mermaider.Cli` installs the same program as `mermaid`, which would clash with
the bin of the official `mermaid` npm package.

The package picks one binary through `optionalDependencies`, as esbuild and Biome do: `@nullean/mermaider-darwin-arm64`,
`@nullean/mermaider-linux-x64`, `@nullean/mermaider-linux-arm64`, `@nullean/mermaider-win32-x64` and
`@nullean/mermaider-win32-arm64`. Linux needs glibc. Documentation: https://mermaider.nullean.net
