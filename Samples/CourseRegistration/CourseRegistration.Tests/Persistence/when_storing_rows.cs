using CourseRegistration.ReadModels;
using ReactiveDomain;
using ReactiveDomain.ReadModels;

namespace CourseRegistration.Tests.Persistence;

/// <summary>
/// The sample's own row types against each store: the columns they compute, and in Postgres the DDL
/// that must agree with them.
/// </summary>
// ReSharper disable once InconsistentNaming
public abstract class when_storing_rows {
	protected abstract IProjectionDb NewDb();

	private static SectionRow Row() => new() {
		Id = Guid.NewGuid(),
		Term = "2026FA",
		CourseCode = "CHEM 101",
		SectionNumber = 1,
		Title = "Title",
		Credits = 4,
		Capacity = 30,
		Meetings = Times.MonWed9
	};

	[Fact]
	public void a_jsonb_column_round_trips() {
		var db = NewDb();
		var row = Row();
		row.Meetings = [.. Times.TueThu13, .. Times.Fri15];
		db.InTransaction(scope => db.Rows<Guid, SectionRow>().Upsert(scope, row));

		Assert.Equal(row.Meetings, db.Rows<Guid, SectionRow>().Get(row.Id)!.Meetings);
	}

	[Fact]
	public void array_columns_round_trip_and_a_read_never_shares_one() {
		var db = NewDb();
		var sections = db.Rows<Guid, SectionRow>();
		var schedules = db.Rows<Guid, ScheduleRow>();
		var section = Row();
		section.Meetings = [.. Times.TueThu13, .. Times.Fri15];
		var schedule = new ScheduleRow { ScheduleId = Guid.NewGuid(), StudentId = Guid.NewGuid(), Term = "2026FA", SectionIds = [Guid.NewGuid(), Guid.NewGuid()] };
		db.InTransaction(scope => {
			sections.Upsert(scope, section);
			schedules.Upsert(scope, schedule);
		});

		Assert.Equal([2, 4, 5], sections.Get(section.Id)!.MeetingDays);
		Assert.Equal(schedule.SectionIds, schedules.Get(schedule.ScheduleId)!.SectionIds);
		schedules.Get(schedule.ScheduleId)!.SectionIds[0] = Guid.Empty;
		Assert.Equal(schedule.SectionIds, schedules.Get(schedule.ScheduleId)!.SectionIds);
	}
}

// ReSharper disable once InconsistentNaming
public sealed class when_storing_rows_in_memory : when_storing_rows {
	protected override IProjectionDb NewDb() => new InMemoryProjectionDb();
}

[Collection(PostgresCollection.Name)]
// ReSharper disable once InconsistentNaming
public sealed class when_storing_rows_in_postgres(PostgresFixture postgres) : when_storing_rows, IDisposable {
	private readonly TestDatabases _databases = new(postgres);

	protected override IProjectionDb NewDb() => new PostgresProjectionDb(_databases.New());

	public void Dispose() => _databases.Dispose();

	/// <summary>Postgres does not let the duplicate in: the expression index is the natural key, case and all.</summary>
	[Fact]
	public void the_natural_key_index_refuses_a_second_row_differing_only_in_case() {
		var db = NewDb();
		var store = db.Rows<Guid, SectionRow>();
		db.InTransaction(scope => store.Upsert(scope, new SectionRow { Id = Guid.NewGuid(), Term = "2026FA", CourseCode = "CHEM 101", SectionNumber = 1 }));

		var refused = Assert.Throws<Npgsql.PostgresException>(() => db.InTransaction(scope =>
			store.Upsert(scope, new SectionRow { Id = Guid.NewGuid(), Term = "2026FA", CourseCode = "chem 101", SectionNumber = 1 })));

		Assert.Equal(Npgsql.PostgresErrorCodes.UniqueViolation, refused.SqlState);
		Assert.Equal("sections_natural_key", refused.ConstraintName);
	}
}
