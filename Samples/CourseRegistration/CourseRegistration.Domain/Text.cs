namespace CourseRegistration.Domain;

internal static class Text {
	/// <summary>The trimmed value; throws when nothing but whitespace is left.</summary>
	public static string Required(string? value, string argumentName) {
		if (string.IsNullOrWhiteSpace(value))
			throw new ArgumentException("A value is required.", argumentName);
		return value.Trim();
	}

	/// <summary>A term code trimmed and upper-cased, the one form events carry, so reads by term find every casing.</summary>
	public static string Term(string? value, string argumentName) => Required(value, argumentName).ToUpperInvariant();
}
