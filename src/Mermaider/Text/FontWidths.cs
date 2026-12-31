namespace Mermaider.Text;

/// <summary>Corrects the estimated text width for the font.</summary>
internal static class FontWidths
{
	private static readonly StringSet MonospaceFamilies = new[]
	{
		"monospace",
		"ui-monospace",
		"Courier",
		"Courier New",
		"Menlo",
		"Monaco",
		"Consolas",
		"Cascadia Code",
		"Fira Code",
		"Source Code Pro",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	/// <summary>The factor that widens an estimated text width to fit <paramref name="font"/>. The factors of the named fonts were measured in a browser.</summary>
	internal static double Correction(string font) => font.ToLowerInvariant() switch
	{
		"verdana" => 1.16,
		"montserrat" => 1.12,
		"poppins" => 1.17,
		"work sans" => 1.15,
		_ => 1,
	};

	/// <summary>True when every glyph of <paramref name="font"/> has the same width.</summary>
	internal static bool IsMonospace(string font) => MonospaceFamilies.Contains(font) || font.EndsWith(" Mono", StringComparison.OrdinalIgnoreCase);
}
