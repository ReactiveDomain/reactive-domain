using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using ReactiveDomain.ReadModels;

namespace CourseRegistration.Tests.Persistence;

/// <summary>A row whose properties are more than one word, one of them an acronym.</summary>
[Table("links")]
public sealed class LinkRow {
	[Key] public Guid Id { get; set; }
	public string URLPath { get; set; } = "";
	public int SeatsHeld { get; set; }
}

// ReSharper disable once InconsistentNaming
public sealed class when_naming_columns {
	[Theory]
	[InlineData("SeatsHeld", "seats_held")]
	[InlineData("URLPath", "url_path")]
	public void a_property_snake_cases_with_acronyms_kept_whole(string property, string column) =>
		Assert.Equal(column, RowMap<LinkRow>.Columns.Single(c => c.Property.Name == property).Name);
}
