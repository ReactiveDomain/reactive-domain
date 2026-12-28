using Dapper;
using Npgsql;

namespace ReactiveDomain.ReadModels;

/// <summary>The read-side database in Postgres, written through Dapper.</summary>
public sealed class PostgresProjectionDb : IProjectionDb {
	private readonly NpgsqlDataSource _dataSource;

	/// <summary>Uses <paramref name="dataSource"/>; the tables must already exist (see <see cref="ProjectionSchema"/>).</summary>
	public PostgresProjectionDb(NpgsqlDataSource dataSource) {
		_dataSource = dataSource;
		Checkpoints = new PostgresCheckpointStore(dataSource);
		Writers = new PostgresProjectionWriters(dataSource);
	}

	/// <inheritdoc/>
	public ICheckpointStore Checkpoints { get; }

	/// <inheritdoc/>
	public IProjectionWriters Writers { get; }

	/// <inheritdoc/>
	public IRowStore<TKey, TRow> Rows<TKey, TRow>() where TKey : notnull where TRow : class, new() =>
		new PostgresRowStore<TKey, TRow>(_dataSource);

	/// <inheritdoc/>
	public void InTransaction(Action<IWriteScope> work) {
		using var connection = _dataSource.OpenConnection();
		using var transaction = connection.BeginTransaction();
		work(new Scope(connection, transaction));
		transaction.Commit();
	}

	internal sealed record Scope(NpgsqlConnection Connection, NpgsqlTransaction Transaction) : IWriteScope;

	internal static Scope Of(IWriteScope scope) =>
		scope as Scope ?? throw new ArgumentException("The scope belongs to a different database.", nameof(scope));
}

/// <summary>One table in Postgres.</summary>
/// <remarks>
/// The SQL is generated from <see cref="RowMap{TRow}"/>, so a row type is its own schema
/// description; the table's DDL must agree with it.
/// </remarks>
public sealed class PostgresRowStore<TKey, TRow> : IRowStore<TKey, TRow> where TKey : notnull where TRow : class, new() {
	private static readonly string Select = $"SELECT {RowMap<TRow>.SelectList} FROM {RowMap<TRow>.QuotedTable}";
	private static readonly string ColumnList = string.Join(", ", RowMap<TRow>.Columns.Select(c => c.Quoted));
	private static readonly string ValueList = string.Join(", ", RowMap<TRow>.Columns.Select(c => c.Parameter));

	private static readonly string InsertSql = $"""
		INSERT INTO {RowMap<TRow>.QuotedTable} ({ColumnList})
		VALUES ({ValueList})
		ON CONFLICT ({RowMap<TRow>.Key.Quoted}) DO NOTHING
		""";

	private static readonly string UpsertSql = $"""
		INSERT INTO {RowMap<TRow>.QuotedTable} ({ColumnList})
		VALUES ({ValueList})
		ON CONFLICT ({RowMap<TRow>.Key.Quoted}) {OnTaken}
		""";

	// A row that is only its key has nothing to set, and an empty SET list is a syntax error.
	private static string OnTaken {
		get {
			var set = RowMap<TRow>.Columns.Where(c => c != RowMap<TRow>.Key).Select(c => $"{c.Quoted} = EXCLUDED.{c.Quoted}").ToList();
			return set.Count == 0 ? "DO NOTHING" : $"DO UPDATE SET {string.Join(", ", set)}";
		}
	}

	private readonly NpgsqlDataSource _dataSource;

	/// <summary>Reads and writes through <paramref name="dataSource"/>.</summary>
	public PostgresRowStore(NpgsqlDataSource dataSource) => _dataSource = dataSource;

	/// <inheritdoc/>
	public TRow? Get(TKey key) {
		using var connection = _dataSource.OpenConnection();
		return connection.QuerySingleOrDefault<TRow>($"{Select} WHERE {RowMap<TRow>.Key.Quoted} = @Key", new { Key = key });
	}

	/// <inheritdoc/>
	public TRow? Get(IWriteScope scope, TKey key) {
		var s = PostgresProjectionDb.Of(scope);
		return s.Connection.QuerySingleOrDefault<TRow>($"{Select} WHERE {RowMap<TRow>.Key.Quoted} = @Key", new { Key = key }, s.Transaction);
	}

	/// <inheritdoc/>
	public IReadOnlyList<TRow> All() {
		using var connection = _dataSource.OpenConnection();
		return connection.Query<TRow>(Select).AsList();
	}

	/// <inheritdoc/>
	public IReadOnlyList<TRow> FindBy(params Match[] matches) {
		if (matches.Length == 0)
			return All();
		var parameters = new DynamicParameters();
		var clauses = matches.Select((m, i) => {
			var column = RowMap<TRow>.Column(m.Column).Quoted;
			// "= NULL" is never true in SQL, while the in-memory store's Equals matches a null
			// column value; IS NULL is what keeps the two stores finding the same rows.
			if (m.Value is null)
				return $"{column} IS NULL";
			parameters.Add($"p{i}", m.Value);
			// UPPER on both sides, so a UNIQUE (UPPER(column)) index serves it. Writing
			// "column = UPPER(@p)" would scan the table and still compare case-sensitively.
			return m.IgnoreCase ? $"UPPER({column}) = UPPER(@p{i})" : $"{column} = @p{i}";
		});
		using var connection = _dataSource.OpenConnection();
		return connection.Query<TRow>($"{Select} WHERE {string.Join(" AND ", clauses)}", parameters).AsList();
	}

	/// <inheritdoc/>
	public TRow? FindOne(params Match[] matches) => RowStoreRules.Single(FindBy(matches));

	/// <inheritdoc/>
	public IReadOnlyList<TRow> FindIn<TValue>(string column, IReadOnlyCollection<TValue> values) {
		var quoted = RowMap<TRow>.Column(column).Quoted;
		if (values.Count == 0)
			return [];
		// "= ANY" is never true of a null, so a null among the values needs its own test; see FindBy.
		var orNull = values.Any(v => v is null) ? $" OR {quoted} IS NULL" : "";
		using var connection = _dataSource.OpenConnection();
		return connection.Query<TRow>(
			$"{Select} WHERE {quoted} = ANY(@Values){orNull}",
			new { Values = values.ToArray() }).AsList();
	}

	/// <inheritdoc/>
	public IReadOnlyList<TRow> Find(RowFilter<TRow> filter) {
		using var connection = _dataSource.OpenConnection();
		return connection.Query<TRow>($"{Select} WHERE {filter.Sql}", Parameters(filter)).AsList();
	}

	/// <inheritdoc/>
	public Page<TRow> Page(RowFilter<TRow>? filter, IReadOnlyList<OrderBy> order, int offset, int limit) {
		var where = filter is null ? "" : $"WHERE {filter.Sql}";
		var parameters = Parameters(filter);
		parameters.Add("Offset", offset);
		parameters.Add("Limit", limit);

		using var connection = _dataSource.OpenConnection();
		// One snapshot for both statements: read committed takes a new one per statement, under which
		// a write landing between them makes the count disagree with the page.
		using var transaction = connection.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
		var total = connection.ExecuteScalar<int>($"SELECT COUNT(*) FROM {RowMap<TRow>.QuotedTable} {where}", parameters, transaction);
		var items = connection.Query<TRow>(
			$"{Select} {where} ORDER BY {OrderSql(order)} OFFSET @Offset LIMIT @Limit", parameters, transaction).AsList();
		transaction.Commit();
		return new Page<TRow>(items, total);
	}

	/// <inheritdoc/>
	public void Upsert(IWriteScope scope, TRow row) {
		var s = PostgresProjectionDb.Of(scope);
		s.Connection.Execute(UpsertSql, row, s.Transaction);
	}

	/// <inheritdoc/>
	public bool Insert(IWriteScope scope, TRow row) {
		var s = PostgresProjectionDb.Of(scope);
		return s.Connection.Execute(InsertSql, row, s.Transaction) == 1;
	}

	/// <inheritdoc/>
	public void Delete(IWriteScope scope, TKey key) {
		var s = PostgresProjectionDb.Of(scope);
		s.Connection.Execute($"DELETE FROM {RowMap<TRow>.QuotedTable} WHERE {RowMap<TRow>.Key.Quoted} = @Key", new { Key = key }, s.Transaction);
	}

	// Arrays (int[], Guid[]) go through as Postgres arrays: Dapper passes them whole to Npgsql rather
	// than expanding them into a list.
	private static DynamicParameters Parameters(RowFilter<TRow>? filter) {
		var parameters = new DynamicParameters();
		foreach (var (name, value) in filter?.Parameters ?? new Dictionary<string, object?>())
			parameters.Add(name, value);
		return parameters;
	}

	// COLLATE "C" sorts text by code point, as the in-memory store does; the database's default
	// collation would order mixed case differently and the two stores would page differently.
	private static string OrderSql(IReadOnlyList<OrderBy> order) =>
		string.Join(", ", RowStoreRules.WithKeyLast<TRow>(order).Select(o => {
			var column = RowMap<TRow>.Column(o.Column);
			var collate = column.Property.PropertyType == typeof(string) ? " COLLATE \"C\"" : "";
			return $"{column.Quoted}{collate} {(o.Descending ? "DESC" : "ASC")}";
		}));
}

/// <summary>Projection checkpoints in the <c>projection_checkpoints</c> table.</summary>
public sealed class PostgresCheckpointStore : ICheckpointStore {
	private readonly NpgsqlDataSource _dataSource;

	/// <summary>Reads through <paramref name="dataSource"/>; writes go through the caller's scope.</summary>
	public PostgresCheckpointStore(NpgsqlDataSource dataSource) => _dataSource = dataSource;

	/// <inheritdoc/>
	public IReadOnlyList<StreamCheckpoint> Load(string projection) {
		using var connection = _dataSource.OpenConnection();
		return connection.Query<(string Stream, long Version)>(
				"SELECT stream_name, version FROM projection_checkpoints WHERE projection = @projection",
				new { projection })
			.Select(r => new StreamCheckpoint(r.Stream, r.Version))
			.ToList();
	}

	/// <inheritdoc/>
	public void Save(IWriteScope scope, string projection, IEnumerable<StreamCheckpoint> checkpoints) {
		var s = PostgresProjectionDb.Of(scope);
		var pending = checkpoints.Where(c => c.Version is not null).ToList();
		if (pending.Count == 0)
			return;
		// One statement however many streams: the save runs on the queue thread in every per-event flush.
		s.Connection.Execute("""
			INSERT INTO projection_checkpoints (projection, stream_name, version, saved_at)
			SELECT @projection, stream, version, now()
			FROM UNNEST(@Streams, @Versions) AS pending (stream, version)
			ON CONFLICT (projection, stream_name) DO UPDATE SET
				version = GREATEST(projection_checkpoints.version, EXCLUDED.version),
				saved_at = EXCLUDED.saved_at
			""", new {
			projection,
			Streams = pending.Select(c => c.StreamName).ToArray(),
			Versions = pending.Select(c => c.Version!.Value).ToArray()
		}, s.Transaction);
	}
}

/// <summary>Writer fences in the <c>projection_writers</c> table.</summary>
public sealed class PostgresProjectionWriters : IProjectionWriters {
	private readonly NpgsqlDataSource _dataSource;

	/// <summary>Claims through <paramref name="dataSource"/>; asserts go through the caller's scope.</summary>
	public PostgresProjectionWriters(NpgsqlDataSource dataSource) => _dataSource = dataSource;

	/// <inheritdoc/>
	public void Claim(string projection, Guid writer) {
		// A flush holding the row's lock (see Assert) makes this wait for its commit, which is the
		// contract: once the claim returns, no earlier writer commits anything more.
		using var connection = _dataSource.OpenConnection();
		connection.Execute("""
			INSERT INTO projection_writers (projection, writer, claimed_at)
			VALUES (@projection, @writer, now())
			ON CONFLICT (projection) DO UPDATE SET writer = EXCLUDED.writer, claimed_at = EXCLUDED.claimed_at
			""", new { projection, writer });
	}

	/// <inheritdoc/>
	public void Assert(IWriteScope scope, string projection, Guid writer) {
		var s = PostgresProjectionDb.Of(scope);
		// The UPDATE re-reads the row under its lock and holds the lock to commit: a newer claim
		// either waits for this transaction, or got there first and this matches no row.
		var held = s.Connection.Execute(
			"UPDATE projection_writers SET writer = writer WHERE projection = @projection AND writer = @writer",
			new { projection, writer }, s.Transaction) == 1;
		if (!held)
			throw new FencedWriterException(projection);
	}
}

internal static class RowStoreRules {
	public static TRow? Single<TRow>(IReadOnlyList<TRow> matches) where TRow : class =>
		matches.Count switch {
			0 => null,
			1 => matches[0],
			_ => throw new InvalidOperationException(
				$"{matches.Count} {typeof(TRow).Name} rows matched where one was expected; a unique index is missing.")
		};

	public static IEnumerable<OrderBy> WithKeyLast<TRow>(IReadOnlyList<OrderBy> order) {
		var key = RowMap<TRow>.Key.Name;
		return order.Any(o => string.Equals(RowMap<TRow>.Column(o.Column).Name, key, StringComparison.Ordinal))
			? order
			: order.Append(new OrderBy(key));
	}
}
