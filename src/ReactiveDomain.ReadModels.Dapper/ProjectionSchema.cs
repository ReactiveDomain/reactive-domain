using Dapper;
using Npgsql;

namespace ReactiveDomain.ReadModels;

/// <summary>The tables the projections themselves need. Idempotent: safe to run on every start, by several instances at once.</summary>
/// <remarks>
/// Only the bookkeeping tables are created here — checkpoints, writer fences and reset keys. The row
/// tables the projections fill are the application's own DDL, written to agree with each row type's
/// <see cref="RowMap{TRow}"/>.
/// </remarks>
public static class ProjectionSchema {
	private const string Sql = """
		CREATE TABLE IF NOT EXISTS projection_checkpoints (
			projection  TEXT        NOT NULL,
			stream_name TEXT        NOT NULL,
			version     BIGINT      NOT NULL,
			saved_at    TIMESTAMPTZ NOT NULL,
			PRIMARY KEY (projection, stream_name)
		);

		CREATE TABLE IF NOT EXISTS projection_writers (
			projection TEXT        PRIMARY KEY,
			writer     UUID        NOT NULL,
			claimed_at TIMESTAMPTZ NOT NULL
		);

		-- Which reset keys have been applied; see ProjectionReset.
		CREATE TABLE IF NOT EXISTS projection_resets (
			reset_key TEXT        PRIMARY KEY,
			reset_at  TIMESTAMPTZ NOT NULL
		);
		""";

	/// <summary>Creates any bookkeeping table that does not exist yet.</summary>
	public static void Create(NpgsqlDataSource dataSource) => Create(dataSource, (_, _) => { });

	/// <summary>
	/// Creates any bookkeeping table that does not exist yet, then runs <paramref name="applicationSchema"/>
	/// for the application's own tables. Choose it over <see cref="Create(NpgsqlDataSource)"/> when instances can start together.
	/// </summary>
	/// <param name="applicationSchema">Idempotent DDL, run on the connection and in the transaction it is handed.</param>
	/// <remarks>
	/// Both run in one transaction that holds a lock for the whole database, so instances starting
	/// together create the schema one at a time. <c>CREATE TABLE IF NOT EXISTS</c> alone does not give
	/// that: two creators can both see no table, and one then fails.
	/// </remarks>
	public static void Create(NpgsqlDataSource dataSource, Action<NpgsqlConnection, NpgsqlTransaction> applicationSchema) {
		using var connection = dataSource.OpenConnection();
		using var transaction = connection.BeginTransaction();
		connection.Execute("SELECT pg_advisory_xact_lock(hashtext('reactive_domain.projection_schema'))", transaction: transaction);
		connection.Execute(Sql, transaction: transaction);
		applicationSchema(connection, transaction);
		transaction.Commit();
	}
}
