using CourseRegistration.ReadModels;
using Npgsql;
using ReactiveDomain.ReadModels;
using Testcontainers.PostgreSql;

namespace CourseRegistration.Tests.Persistence;

/// <summary>
/// One Postgres server for the whole run. Each test gets a schema of its own, so tests share the
/// server and nothing else.
/// </summary>
/// <remarks>
/// Set <c>COURSE_REGISTRATION_POSTGRES</c> to a connection string to use a server already running;
/// its test schemas are dropped afterwards. Otherwise Testcontainers starts a throwaway one.
/// </remarks>
public sealed class PostgresFixture : IAsyncLifetime {
	private const string ServerVariable = "COURSE_REGISTRATION_POSTGRES";

	private readonly string? _server = Environment.GetEnvironmentVariable(ServerVariable);
	private readonly PostgreSqlContainer? _container;
	private readonly List<string> _schemas = [];

	public PostgresFixture() {
		if (string.IsNullOrWhiteSpace(_server))
			_container = new PostgreSqlBuilder("postgres:16-alpine").Build();
	}

	private string ConnectionString => _container?.GetConnectionString() ?? _server!;

	public Task InitializeAsync() => _container?.StartAsync() ?? Task.CompletedTask;

	/// <summary>A data source on a new schema with every table created, owned by the caller. Take it through <see cref="TestDatabases"/>.</summary>
	public NpgsqlDataSource NewDatabase() {
		var dataSource = NewEmptyDatabase();
		RegistrationSchema.Create(dataSource);
		return dataSource;
	}

	/// <summary>A data source on a new schema with no tables in it, owned by the caller. Take it through <see cref="TestDatabases"/>.</summary>
	public NpgsqlDataSource NewEmptyDatabase() {
		var schema = $"t_{Guid.NewGuid():N}";
		Execute($"CREATE SCHEMA {schema}");
		var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { SearchPath = schema };
		lock (_schemas)
			_schemas.Add(schema);
		return NpgsqlDataSource.Create(builder.ConnectionString);
	}

	public async Task DisposeAsync() {
		if (_container is not null) {
			await _container.DisposeAsync();
			return;
		}
		foreach (var schema in _schemas)
			Execute($"DROP SCHEMA IF EXISTS {schema} CASCADE");
	}

	private void Execute(string sql) {
		using var admin = NpgsqlDataSource.Create(ConnectionString);
		using var command = admin.CreateCommand(sql);
		command.ExecuteNonQuery();
	}
}

/// <summary>
/// The databases one test opens, given back when the test ends. A data source's pool holds its
/// server connections until the source is disposed, so a run whose tests keep theirs open past
/// their own end reaches the server's connection cap mid-run.
/// </summary>
public sealed class TestDatabases(PostgresFixture postgres) : IDisposable {
	private readonly List<NpgsqlDataSource> _open = [];

	/// <summary>A database with every table created, disposed with the test.</summary>
	public NpgsqlDataSource New() => Own(postgres.NewDatabase());

	/// <summary>A database with no tables in it, disposed with the test.</summary>
	public NpgsqlDataSource NewEmpty() => Own(postgres.NewEmptyDatabase());

	private NpgsqlDataSource Own(NpgsqlDataSource dataSource) {
		lock (_open)
			_open.Add(dataSource);
		return dataSource;
	}

	public void Dispose() {
		lock (_open) {
			foreach (var dataSource in _open)
				dataSource.Dispose();
			_open.Clear();
		}
	}
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture> {
	public const string Name = "postgres";
}

/// <summary>Throws before committing the next transactions it is told to, after their work has run, so nothing they wrote is kept.</summary>
internal sealed class FaultyDb(IProjectionDb inner) : IProjectionDb {
	private int _throwsLeft;

	public int Commits { get; private set; }

	/// <summary>How many transactions have run their work, kept or not.</summary>
	public int Attempts => Volatile.Read(ref _attempts);

	private int _attempts;

	public void ThrowBeforeNextCommit(int count = 1) => Interlocked.Exchange(ref _throwsLeft, count);

	public IRowStore<TKey, TRow> Rows<TKey, TRow>() where TKey : notnull where TRow : class, new() => inner.Rows<TKey, TRow>();

	public ICheckpointStore Checkpoints => inner.Checkpoints;

	public IProjectionWriters Writers => inner.Writers;

	public void InTransaction(Action<IWriteScope> work) {
		inner.InTransaction(scope => {
			work(scope);
			Interlocked.Increment(ref _attempts);
			if (Interlocked.Decrement(ref _throwsLeft) >= 0)
				throw new InvalidOperationException("thrown before commit");
			Interlocked.Exchange(ref _throwsLeft, 0);
		});
		Commits++;
	}
}
