using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ReactiveDomain.EventStore;
using ReactiveDomain.StreamStore.Grpc;
using ReactiveDomain.StreamStore.Storage;

namespace ReactiveDomain.Testing.EventStore;

/// <summary>
/// The shared in-process StreamStore host for test connections: one ASP.NET TestServer per test
/// process serving the SQLite multi-database engine, reached through an in-memory handler with no
/// socket. <see cref="CreateConnection"/> gives each caller its own partition — its own database —
/// so tests sharing the host cannot see each other's streams.
/// </summary>
public static class StreamStoreTestHost {
	// esdb scheme and tls=false select plaintext HTTP/2; the host name is never resolved because
	// every request goes through the TestServer's in-memory handler.
	private static readonly Uri ConnectionUri = new("esdb://in-process:2113?tls=false");

	// The WebApplication is intentionally never disposed: the host lives exactly as long as the
	// test process, and its backing files sit in a fresh temp subdirectory per process.
	private static readonly Lazy<TestServer> LazyServer = new(StartServer,
		LazyThreadSafetyMode.ExecutionAndPublication);

	private static TestServer StartServer() {
		var dataDirectory = Directory.CreateTempSubdirectory("rd-streamstore-test-");
		var builder = WebApplication.CreateSlimBuilder();
		builder.WebHost.UseTestServer();
		builder.Services.AddGrpc();
		builder.Services.AddStreamStoreSqliteMultiDb(new DirectoryInfo(dataDirectory.FullName));
		var app = builder.Build();
		app.MapGrpcService<MultiDbStreams>();
		app.StartAsync().GetAwaiter().GetResult();
		// Resolve eagerly so the engine boots now, not inside the first test's first call.
		_ = app.Services.GetRequiredService<MultiDbStreams>();
		return app.GetTestServer();
	}

	/// <summary>
	/// Opens a connection to the shared in-process store on a fresh partition: a database of its
	/// own, provisioned on first use, that no other connection from this method ever routes to.
	/// </summary>
	/// <param name="connectionName">Name used for log disambiguation.</param>
	public static GrpcConnectionWrapper CreateConnection(string connectionName) {
		var server = LazyServer.Value;
		return new GrpcConnectionWrapper(connectionName, ConnectionUri,
			partition: NewPartition(),
			createHttpMessageHandler: server.CreateHandler);
	}

	// Partition ids must match ^[a-z][a-z0-9_]*$; "N"-format guids are lowercase hex.
	private static string NewPartition() => $"t{Guid.NewGuid():N}";
}
