using Npgsql;

namespace ReactiveDomain.ReadModels.Tests;

/// <summary>Rebuilds: reset keys claimed once, one projection rebuilt alone. Postgres only, as the reset is.</summary>
[Collection(PostgresCollection.Name)]
// ReSharper disable once InconsistentNaming
public sealed class when_resetting_projections_in_postgres(PostgresFixture postgres) {
	private static void Seed(IProjectionDb db, string projection, Guid thing) {
		var store = db.Rows<Guid, ThingCountRow>();
		db.InTransaction(scope => {
			store.Upsert(scope, new ThingCountRow { Id = thing, Total = 1 });
			db.Checkpoints.Save(scope, projection, [new StreamCheckpoint("s", 3)]);
		});
	}

	[SkippableFact]
	public void a_reset_key_rebuilds_the_projections_once_and_a_new_key_rebuilds_again() {
		var dataSource = postgres.NewDatabase();
		var db = new PostgresProjectionDb(dataSource);
		var thing = Guid.NewGuid();
		Seed(db, nameof(CountsRM), thing);

		Assert.True(ProjectionReset.ResetOnce(dataSource, "deploy-1", typeof(CountsRM)));
		Assert.Null(db.Rows<Guid, ThingCountRow>().Get(thing));
		Assert.Empty(db.Checkpoints.Load(nameof(CountsRM)));

		Seed(db, nameof(CountsRM), thing);
		Assert.False(ProjectionReset.ResetOnce(dataSource, "deploy-1", typeof(CountsRM)));
		Assert.NotNull(db.Rows<Guid, ThingCountRow>().Get(thing));

		Assert.True(ProjectionReset.ResetOnce(dataSource, "deploy-2", typeof(CountsRM)));
		Assert.Null(db.Rows<Guid, ThingCountRow>().Get(thing));
	}

	/// <summary>
	/// In a rolling deploy the old instance outlives the reset. A flush of its would put one row and a
	/// checkpoint at the end back, and the replacement would resume past all the history it never read.
	/// </summary>
	[SkippableFact]
	public void a_projection_still_running_at_the_reset_writes_nothing_back_and_its_replacement_rebuilds_everything() {
		var dataSource = postgres.NewDatabase();
		using var h = new Harness(new PostgresProjectionDb(dataSource));
		var first = h.Count(by: 5);
		var old = h.Start(new CountsRM(h.Connection, h.Db));

		Assert.True(ProjectionReset.ResetOnce(dataSource, "deploy-1", typeof(CountsRM)));
		var second = h.Count(by: 2);
		Harness.Eventually(() => old.Idle && old.Applied(second) == 2, "the old instance did not handle the event");

		var replacement = h.Start(new CountsRM(h.Connection, h.Db));

		var rows = h.Db.Rows<Guid, ThingCountRow>();
		Assert.Equal(5, rows.Get(first)?.Total);
		Assert.Equal(2, rows.Get(second)?.Total);
		Assert.IsType<FencedWriterException>(old.Fault);
		Assert.Null(replacement.Fault);
	}

	[SkippableFact]
	public void rebuilding_one_projection_leaves_the_others_checkpoints_alone() {
		var dataSource = postgres.NewDatabase();
		var db = new PostgresProjectionDb(dataSource);
		var thing = Guid.NewGuid();
		Seed(db, nameof(CountsRM), thing);
		db.InTransaction(scope => db.Checkpoints.Save(scope, "other", [new StreamCheckpoint("s", 7)]));

		ProjectionReset.Rebuild(dataSource, typeof(CountsRM));

		Assert.Null(db.Rows<Guid, ThingCountRow>().Get(thing));
		Assert.Empty(db.Checkpoints.Load(nameof(CountsRM)));
		Assert.Single(db.Checkpoints.Load("other"));
	}

	[SkippableFact]
	public void creating_the_schema_again_changes_nothing() {
		var dataSource = postgres.NewDatabase();
		var db = new PostgresProjectionDb(dataSource);
		db.InTransaction(scope => db.Checkpoints.Save(scope, "p", [new StreamCheckpoint("s", 1)]));

		ProjectionSchema.Create(dataSource);

		Assert.Single(db.Checkpoints.Load("p"));
	}
}
