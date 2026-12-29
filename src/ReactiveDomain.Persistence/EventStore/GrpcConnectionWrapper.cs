using System.Diagnostics;
using System.Reactive;
using Grpc.Core;
using Grpc.Core.Interceptors;
using KurrentDB.Client;
using ReactiveDomain.Grpc;
using ReactiveDomain.Logging;
using EsdbEventData = KurrentDB.Client.EventData;
using EsdbPosition = KurrentDB.Client.Position;
using EsdbStreamPosition = KurrentDB.Client.StreamPosition;
using EventDataRD = ReactiveDomain.EventData;
using PositionRD = ReactiveDomain.Position;
using RecordedEventRD = ReactiveDomain.RecordedEvent;
using StreamDeletedExceptionRD = ReactiveDomain.StreamDeletedException;
using SubscriptionDropReasonRD = ReactiveDomain.SubscriptionDropReason;
using UserCredentialsRD = ReactiveDomain.UserCredentials;
using WrongExpectedVersionExceptionRD = ReactiveDomain.WrongExpectedVersionException;

namespace ReactiveDomain.EventStore;

/// <summary>
/// <see cref="IStreamStoreConnectionGrpc"/> over stock <see cref="KurrentDBClient"/> (KurrentDB / ESDB
/// gRPC wire). V1 <c>SubscribeToAll</c> / <c>SubscribeToAllFrom</c> keep the classic resolve-links
/// default — use <see cref="IStreamStoreConnectionGrpc.SubscribeToAllFiltered"/> with
/// <see cref="StreamStoreEventFilter.ExcludeSystemEvents"/> for the domain-only <c>$all</c> view.
/// </summary>
/// <remarks>
/// Authentication is connection-scoped via gRPC client interceptors, analogous to optional
/// connection-level <see cref="UserCredentials"/> on <see cref="EventStoreConnectionWrapper"/>.
/// Pass optional <see cref="UserCredentials"/> on the primary constructor for basic auth, or use the
/// <see cref="BearerToken"/> constructor for bearer auth — do not mix schemes. Per-call
/// <see cref="UserCredentials"/> on individual methods are not supported and throw
/// <see cref="NotSupportedException"/>: the .NET gRPC client drops per-call credentials on insecure
/// (h2c) channels, so connection-wide headers are the reliable mechanism (unlike the TCP wrapper).
/// <para>The synchronous members park the calling thread until a thread pool thread completes the call.
/// From a pool thread prefer <see cref="IStreamStoreConnectionAsync"/>, which this same instance also
/// implements.</para>
/// </remarks>
public sealed class GrpcConnectionWrapper : IStreamStoreConnectionGrpc, IStreamStoreConnectionAsync {
	private const int ReadAttempts = 2;

	private readonly KurrentDBClient _client;
	private readonly string? _partition;
	private readonly ILogger _logger;
	private readonly HashSet<IDisposable> _subscriptions = new();
	private readonly object _subscriptionsLock = new();
	private int _disposed;

	/// <summary>
	/// Creates a connection, optionally with connection-scoped basic auth (same credential type as
	/// <see cref="EventStoreConnectionWrapper"/>).
	/// </summary>
	/// <param name="connectionName">Name used for log disambiguation.</param>
	/// <param name="connectionString">KurrentDB / ESDB URI (e.g. <c>esdb://host:2113?tls=false</c>).</param>
	/// <param name="credentials">
	/// Optional username/password stamped on every call via a basic-auth interceptor. Omit or pass
	/// null for no authentication.
	/// </param>
	/// <param name="partition">
	/// Optional partition header value stamped on every call. Pass as a named argument when also
	/// omitting credentials. Stream names stay partition-relative on this connection: a host that
	/// reports them partition-qualified (<c>{partition}.{stream}</c>) has the prefix stripped on
	/// delivery, so names read back match the names sent.
	/// </param>
	/// <param name="createHttpMessageHandler">
	/// Optional handler factory (e.g. ASP.NET TestServer <c>CreateHandler</c>) so the client can talk
	/// to an in-process host with no socket.
	/// </param>
	/// <param name="logger">
	/// Optional logger; defaults to <see cref="LogManager.GetLogger(string)"/> for this type.
	/// </param>
	public GrpcConnectionWrapper(
		string connectionName,
		Uri connectionString,
		UserCredentialsRD? credentials = null,
		string? partition = null,
		Func<HttpMessageHandler>? createHttpMessageHandler = null,
		ILogger? logger = null) {
		ConnectionName = connectionName;
		_partition = partition;
		_logger = logger ?? LogManager.GetLogger(nameof(GrpcConnectionWrapper));
		_client = CreateClient(connectionString, partition, createHttpMessageHandler, credentials);
	}

	/// <summary>
	/// Creates a connection that stamps a bearer token on every gRPC call.
	/// </summary>
	/// <param name="connectionName">Name used for log disambiguation.</param>
	/// <param name="connectionString">KurrentDB / ESDB URI (e.g. <c>esdb://host:2113?tls=false</c>).</param>
	/// <param name="bearerToken">Bearer token for the <c>authorization</c> header.</param>
	/// <param name="partition">Optional partition header value stamped on every call.</param>
	/// <param name="createHttpMessageHandler">
	/// Optional handler factory (e.g. ASP.NET TestServer <c>CreateHandler</c>) so the client can talk
	/// to an in-process host with no socket.
	/// </param>
	/// <param name="logger">
	/// Optional logger; defaults to <see cref="LogManager.GetLogger(string)"/> for this type.
	/// </param>
	/// <exception cref="ArgumentNullException">Thrown when <paramref name="bearerToken"/> is null.</exception>
	public GrpcConnectionWrapper(
		string connectionName,
		Uri connectionString,
		BearerToken bearerToken,
		string? partition = null,
		Func<HttpMessageHandler>? createHttpMessageHandler = null,
		ILogger? logger = null) {
		ArgumentNullException.ThrowIfNull(bearerToken);
		ConnectionName = connectionName;
		_partition = partition;
		_logger = logger ?? LogManager.GetLogger(nameof(GrpcConnectionWrapper));
		_client = CreateClient(connectionString, partition, createHttpMessageHandler, bearerToken);
	}

	private static KurrentDBClient CreateClient(
		Uri connectionString,
		string? partition,
		Func<HttpMessageHandler>? createHttpMessageHandler,
		UserCredentialsRD? credentials) =>
		CreateClientCore(connectionString, partition, createHttpMessageHandler,
			credentials is null
				? null
				: [new BasicAuthInterceptor(credentials.Username, credentials.Password)]);

	private static KurrentDBClient CreateClient(
		Uri connectionString,
		string? partition,
		Func<HttpMessageHandler>? createHttpMessageHandler,
		BearerToken bearerToken) =>
		CreateClientCore(connectionString, partition, createHttpMessageHandler,
			[new BearerTokenInterceptor(bearerToken.Value)]);

	private static KurrentDBClient CreateClientCore(
		Uri connectionString,
		string? partition,
		Func<HttpMessageHandler>? createHttpMessageHandler,
		List<Interceptor>? interceptors) {
		var settings = KurrentDBClientSettings.Create(connectionString.ToString());
		settings.DefaultDeadline = TimeSpan.FromMinutes(2);
		if (createHttpMessageHandler is not null) {
			settings.CreateHttpMessageHandler = createHttpMessageHandler;
		}

		interceptors ??= [];
		if (partition is not null) {
			interceptors.Add(new PartitionInterceptor(partition));
		}
		if (interceptors.Count > 0) {
			settings.Interceptors = interceptors;
		}
		return new KurrentDBClient(settings);
	}

	/// <summary>
	/// Per-call credentials are not supported on the gRPC wrapper. Pass connection-level
	/// <see cref="UserCredentials"/> or a <see cref="BearerToken"/> to the constructor instead.
	/// Unlike <see cref="EventStoreConnectionWrapper"/>, method-level credentials cannot override
	/// connection auth (gRPC <c>CallCredentials</c> are dropped on insecure channels).
	/// </summary>
	/// <exception cref="NotSupportedException">Always thrown when <paramref name="credentials"/> is non-null.</exception>
	internal static void RejectPerCallCredentials(UserCredentialsRD? credentials) {
		if (credentials is not null) {
			throw new NotSupportedException(
				"Per-call UserCredentials are not supported on GrpcConnectionWrapper. " +
				"Pass UserCredentials or BearerToken to the constructor so auth is stamped via " +
				"connection-wide gRPC interceptors (required on h2c / tls=false channels).");
		}
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public string ConnectionName { get; }

	/// <summary>How long a read waits for the store to send something before giving up. Defaults to 30 seconds.</summary>
	/// <remarks>
	/// The wait starts again with each event, so a long read that keeps moving is never cut off. A read that gives up
	/// is tried once more, and then throws <see cref="TimeoutException"/>. Subscriptions are not affected.
	/// Use <see cref="Timeout.InfiniteTimeSpan"/> to wait forever.
	/// </remarks>
	/// <exception cref="ArgumentOutOfRangeException">The value is zero, or negative and not infinite.</exception>
	public TimeSpan ReadTimeout {
		get;
		init {
			if (value != Timeout.InfiniteTimeSpan) {
				ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
			}
			field = value;
		}
	} = TimeSpan.FromSeconds(30);

	private IDisposable TrackSubscription(CancellationTokenSource cts) {
		var subscription = new SubscriptionDisposable(cts);
		lock (_subscriptionsLock) {
			_subscriptions.Add(subscription);
		}
		return subscription;
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public void Dispose() => Close();

	/// <inheritdoc cref="IStreamStoreConnection"/>
	/// <remarks>
	/// No-op that satisfies <see cref="IStreamStoreConnection"/>. The underlying
	/// <see cref="KurrentDBClient"/> is created during construction and is ready for use; the client
	/// may connect lazily on the first RPC.
	/// </remarks>
	public void Connect() { }

	/// <inheritdoc cref="IStreamStoreConnection"/>
	/// <remarks>
	/// Shuts everything down: cancels/disposes all tracked subscription pumps, then disposes the
	/// underlying <see cref="KurrentDBClient"/>. Idempotent. In-flight callbacks may still run
	/// briefly after return; that is accepted — the goal is full teardown, not a quiet barrier.
	/// </remarks>
	public void Close() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) {
			return;
		}

		IDisposable[] outstanding;
		lock (_subscriptionsLock) {
			outstanding = [.. _subscriptions];
			_subscriptions.Clear();
		}
		foreach (var subscription in outstanding) {
			subscription.Dispose();
		}
		_client.Dispose();
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	/// <exception cref="StreamDeletedExceptionRD">The stream is hard-deleted.</exception>
	public WriteResult AppendToStream(string stream, long expectedVersion, UserCredentialsRD? credentials = null,
		params EventDataRD[] events) {
		RejectPerCallCredentials(credentials);
		ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -2);
		IWriteResult result;
		try {
			result = _client.AppendToStreamAsync(stream, ToStreamState(expectedVersion), events.Select(ToEventData))
				.GetAwaiter().GetResult();
		} catch (KurrentDB.Client.WrongExpectedVersionException ex) {
			throw new WrongExpectedVersionExceptionRD(stream, (int)ex.ActualStreamState.ToInt64(),
				(int)expectedVersion, ex);
		} catch (KurrentDB.Client.StreamDeletedException ex) {
			throw new StreamDeletedExceptionRD(new StreamName(stream), ex);
		}

		return ToWriteResult(result, stream, expectedVersion);
	}

	/// <inheritdoc/>
	/// <exception cref="StreamDeletedExceptionRD">The stream is hard-deleted.</exception>
	public async Task<WriteResult> AppendToStreamAsync(string stream, long expectedVersion,
		IEnumerable<EventDataRD> events, CancellationToken cancellationToken = default) {
		ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -2);
		ArgumentNullException.ThrowIfNull(events);
		cancellationToken.ThrowIfCancellationRequested();
		// Materialized here because the client enumerates later, and on a thread of its choosing.
		var toAppend = events.Select(ToEventData).ToArray();
		IWriteResult result;
		Task<IWriteResult>? append = null;
		try {
			append = _client.AppendToStreamAsync(stream, ToStreamState(expectedVersion), toAppend,
				cancellationToken: cancellationToken);
			// WaitAsync because the client stops watching its token once a batched append is queued.
			result = await append.WaitAsync(cancellationToken).ConfigureAwait(false);
		} catch (KurrentDB.Client.WrongExpectedVersionException ex) {
			throw new WrongExpectedVersionExceptionRD(stream, (int)ex.ActualStreamState.ToInt64(),
				(int)expectedVersion, ex);
		} catch (KurrentDB.Client.StreamDeletedException ex) {
			throw new StreamDeletedExceptionRD(new StreamName(stream), ex);
		} catch (Exception ex) when (IsCancellation(ex, cancellationToken)) {
			// WaitAsync may have left the append running; observe its fault so it is not raised as unobserved.
			_ = append?.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
				TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
			throw new OperationCanceledException(ex.Message, ex, cancellationToken);
		}

		return ToWriteResult(result, stream, expectedVersion);
	}

	private static WriteResult ToWriteResult(IWriteResult result, string stream, long expectedVersion) =>
		result switch {
			SuccessResult success => new WriteResult(success.NextExpectedVersion, FromEsdbPosition(success.LogPosition)),
			WrongExpectedVersionResult wev => throw new WrongExpectedVersionExceptionRD(stream,
				(int)wev.ActualStreamState.ToInt64(), (int)expectedVersion),
			_ => throw new InvalidOperationException($"Unexpected result type: {result.GetType().Name}")
		};

	// The client reports a cancelled call as either exception, depending on where the token caught it, and
	// the second may name a token of its own. Callers are owed one exception naming theirs.
	private static bool IsCancellation(Exception ex, CancellationToken cancellationToken) =>
		cancellationToken.IsCancellationRequested &&
		ex is RpcException { StatusCode: StatusCode.Cancelled } or OperationCanceledException;

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public StreamEventsSlice ReadStreamForward(string stream, long start, long count,
		UserCredentialsRD? credentials = null) {
		RejectPerCallCredentials(credentials);
		ValidateForwardRead(start, count);

		try {
			var read = ReadAsync(Direction.Forwards, stream, new EsdbStreamPosition((ulong)start), count,
				CancellationToken.None).GetAwaiter().GetResult();
			return read.ToForwardSlice(stream, start, read.LacksLastEventNumber ? TryGetLastEventNumber(stream) : null);
		} catch (KurrentDB.Client.StreamDeletedException) {
			return new StreamDeletedSlice(stream);
		}
	}

	/// <inheritdoc/>
	public async Task<StreamEventsSlice> ReadStreamForwardAsync(string stream, long start, long count,
		CancellationToken cancellationToken = default) {
		ValidateForwardRead(start, count);
		try {
			var read = await ReadAsync(Direction.Forwards, stream, new EsdbStreamPosition((ulong)start), count,
				cancellationToken).ConfigureAwait(false);
			return read.ToForwardSlice(stream, start, read.LacksLastEventNumber
				? await TryGetLastEventNumberAsync(stream, cancellationToken).ConfigureAwait(false)
				: null);
		} catch (KurrentDB.Client.StreamDeletedException) {
			return new StreamDeletedSlice(stream);
		} catch (Exception ex) when (IsCancellation(ex, cancellationToken)) {
			throw new OperationCanceledException(ex.Message, ex, cancellationToken);
		}
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public StreamEventsSlice ReadStreamBackward(string stream, long start, long count,
		UserCredentialsRD? credentials = null) {
		RejectPerCallCredentials(credentials);
		ValidateBackwardRead(start, count);

		try {
			var read = ReadAsync(Direction.Backwards, stream, ToBackwardStart(start), count,
				CancellationToken.None).GetAwaiter().GetResult();
			return read.ToBackwardSlice(stream, start, count,
				read.LacksLastEventNumber ? TryGetLastEventNumber(stream) : null);
		} catch (KurrentDB.Client.StreamDeletedException) {
			return new StreamDeletedSlice(stream);
		}
	}

	/// <inheritdoc/>
	public async Task<StreamEventsSlice> ReadStreamBackwardAsync(string stream, long start, long count,
		CancellationToken cancellationToken = default) {
		ValidateBackwardRead(start, count);
		try {
			var read = await ReadAsync(Direction.Backwards, stream, ToBackwardStart(start), count,
				cancellationToken).ConfigureAwait(false);
			return read.ToBackwardSlice(stream, start, count, read.LacksLastEventNumber
				? await TryGetLastEventNumberAsync(stream, cancellationToken).ConfigureAwait(false)
				: null);
		} catch (KurrentDB.Client.StreamDeletedException) {
			return new StreamDeletedSlice(stream);
		} catch (Exception ex) when (IsCancellation(ex, cancellationToken)) {
			throw new OperationCanceledException(ex.Message, ex, cancellationToken);
		}
	}

	private async Task<StreamRead> ReadAsync(Direction direction, string stream, EsdbStreamPosition from, long count,
		CancellationToken cancellationToken, bool resolveLinkTos = true) {
		for (var attempt = 1; attempt <= ReadAttempts; attempt++) {
			var read = await TryReadAsync(direction, stream, from, count, resolveLinkTos, cancellationToken)
				.ConfigureAwait(false);
			if (read is not null) {
				return read;
			}
			_logger.Error("Read of {0} on {1} received nothing for {2} (attempt {3} of {4}).", stream, ConnectionName,
				ReadTimeout, attempt, ReadAttempts);
		}
		throw new TimeoutException(
			$"Read of {stream} received nothing for {ReadTimeout}, on each of {ReadAttempts} attempts.");
	}

	/// <summary>Reads once, or returns null if the store went quiet for <see cref="ReadTimeout"/>.</summary>
	private async Task<StreamRead?> TryReadAsync(Direction direction, string stream, EsdbStreamPosition from, long count,
		bool resolveLinkTos, CancellationToken cancellationToken) {
		cancellationToken.ThrowIfCancellationRequested();
		using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		quiet.CancelAfter(ReadTimeout);
		var read = new StreamRead(_partition);
		try {
			await foreach (var message in _client.ReadStreamAsync(direction, stream, from, count,
							   resolveLinkTos: resolveLinkTos, cancellationToken: quiet.Token).Messages.ConfigureAwait(false)) {
				quiet.CancelAfter(ReadTimeout);
				read.Add(message);
			}
			return read;
		} catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsCancellation(ex, quiet.Token)) {
			return null;
		}
	}

	private static void ValidateForwardRead(long start, long count) {
		ArgumentOutOfRangeException.ThrowIfGreaterThan(count, int.MaxValue);
		ArgumentOutOfRangeException.ThrowIfNegative(start);
	}

	private static void ValidateBackwardRead(long start, long count) {
		ArgumentOutOfRangeException.ThrowIfGreaterThan(count, int.MaxValue);
		ArgumentOutOfRangeException.ThrowIfLessThan(start, -1);
	}

	private static EsdbStreamPosition ToBackwardStart(long start) =>
		start < 0 ? EsdbStreamPosition.End : new EsdbStreamPosition((ulong)start);

	private long? TryGetLastEventNumber(string stream) =>
		TryGetLastEventNumberAsync(stream, CancellationToken.None).GetAwaiter().GetResult();

	private async Task<long?> TryGetLastEventNumberAsync(string stream, CancellationToken cancellationToken) =>
		(await ReadAsync(Direction.Backwards, stream, EsdbStreamPosition.End, 1, cancellationToken, resolveLinkTos: false)
			.ConfigureAwait(false)).FirstEventNumber;

	/// <summary>Collects one read's messages and turns them into a slice.</summary>
	private sealed class StreamRead(string? partition) {
		private readonly List<RecordedEventRD> _events = [];
		private long _lastEventNumber = -1;
		private bool _notFound;

		/// <summary>True when the read said nothing about where the stream ends, so the caller must look it up.</summary>
		public bool LacksLastEventNumber => !_notFound && _events.Count == 0 && _lastEventNumber < 0;

		public long? FirstEventNumber => _events.Count > 0 ? _events[0].EventNumber : null;

		public void Add(StreamMessage message) {
			switch (message) {
				case StreamMessage.NotFound:
					_notFound = true;
					break;
				case StreamMessage.LastStreamPosition(var position):
					_lastEventNumber = position.ToInt64();
					break;
				case StreamMessage.Event(var resolvedEvent):
					var recorded = ToRecordedEvent(resolvedEvent, partition);
					if (recorded is not null) {
						_events.Add(recorded);
					}
					break;
			}
		}

		public StreamEventsSlice ToForwardSlice(string stream, long start, long? lookedUpLastEventNumber) {
			if (_notFound || LacksLastEventNumber && lookedUpLastEventNumber is null) {
				return new StreamNotFoundSlice(stream);
			}

			var lastEventNumber = _lastEventNumber >= 0
				? _lastEventNumber
				: lookedUpLastEventNumber ?? _events[^1].EventNumber;
			var nextEventNumber = _events.Count > 0
				? _events[^1].EventNumber + 1
				: Math.Min(start, lastEventNumber + 1);
			var isEndOfStream = (_events.Count > 0 ? _events[^1].EventNumber : start - 1) >= lastEventNumber;

			return new StreamEventsSlice(stream, start, ReadDirection.Forward, _events.ToArray(), nextEventNumber,
				lastEventNumber, isEndOfStream);
		}

		public StreamEventsSlice ToBackwardSlice(string stream, long start, long count, long? lookedUpLastEventNumber) {
			if (_notFound || LacksLastEventNumber && lookedUpLastEventNumber is null) {
				return new StreamNotFoundSlice(stream);
			}

			var lastEventNumber = _lastEventNumber >= 0
				? _lastEventNumber
				: lookedUpLastEventNumber ?? _events[0].EventNumber;
			var nextEventNumber = _events.Count > 0 ? _events[^1].EventNumber - 1 : start - count;
			var isEndOfStream = _events.Count > 0 && _events[^1].EventNumber == 0;

			return new StreamEventsSlice(stream, start, ReadDirection.Backward, _events.ToArray(), nextEventNumber,
				lastEventNumber, isEndOfStream);
		}
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public IDisposable SubscribeToStream(string stream, Action<RecordedEventRD> eventAppeared,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null,
		UserCredentialsRD? credentials = null) {
		RejectPerCallCredentials(credentials);
		var cts = new CancellationTokenSource();
		var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = Task.Run(async () => {
			try {
				await foreach (var message in _client.SubscribeToStream(stream, FromStream.End, resolveLinkTos: true,
								   cancellationToken: cts.Token)
								   .Messages.WithCancellation(cts.Token)) {
					established.TrySetResult();
					if (message is not StreamMessage.Event(var resolvedEvent)) {
						continue;
					}

					try {
						var recorded = ToRecordedEvent(resolvedEvent, _partition);
						if (recorded is not null) {
							eventAppeared(recorded);
						}
					} catch (Exception ex) {
						_logger.TraceException(ex, "An error occurred in the eventAppeared callback");
						subscriptionDropped?.Invoke(SubscriptionDropReasonRD.SubscribingError, ex);
						// return (not break): stop the pump after a handler throw — same contract as *From.
						return;
					}
				}
			} catch (OperationCanceledException ex) {
				established.TrySetResult();
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.UserInitiated, ex);
			} catch (Exception ex) {
				established.TrySetException(ex);
				_logger.TraceException(ex, "An error occurred in subscription callback");
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.ServerError, ex);
			}
		}, cts.Token);
		EnsureEstablished(established.Task, cts);
		return TrackSubscription(cts);
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public IDisposable SubscribeToStreamFrom(string stream, long? lastCheckpoint, CatchUpSubscriptionSettings? settings,
		Action<RecordedEventRD> eventAppeared, Action<Unit>? liveProcessingStarted = null,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null,
		UserCredentialsRD? credentials = null) {
		RejectPerCallCredentials(credentials);
		var cts = new CancellationTokenSource();
		var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = Task.Run(async () => {
			try {
				await foreach (var message in _client.SubscribeToStream(stream,
									   lastCheckpoint.HasValue
										   ? FromStream.After(new EsdbStreamPosition((ulong)lastCheckpoint))
										   : FromStream.Start,
									   resolveLinkTos: true,
									   cancellationToken: cts.Token)
								   .Messages.WithCancellation(cts.Token)) {
					established.TrySetResult();
					switch (message) {
						case StreamMessage.CaughtUp:
							liveProcessingStarted?.Invoke(Unit.Default);
							continue;
						case StreamMessage.Event(var resolvedEvent):
							try {
								var recorded = ToRecordedEvent(resolvedEvent, _partition);
								if (recorded is not null) {
									eventAppeared(recorded);
								}
								continue;
							} catch (Exception ex) {
								_logger.TraceException(ex, "An error occurred in the eventAppeared callback");
								subscriptionDropped?.Invoke(SubscriptionDropReasonRD.SubscribingError, ex);
								return;
							}
					}
				}
			} catch (OperationCanceledException ex) {
				established.TrySetResult();
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.UserInitiated, ex);
			} catch (Exception ex) {
				established.TrySetException(ex);
				_logger.TraceException(ex, "An error occurred in subscription callback");
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.ServerError, ex);
			}
		}, cts.Token);
		EnsureEstablished(established.Task, cts);
		return TrackSubscription(cts);
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public IDisposable SubscribeToAll(Action<RecordedEventRD> eventAppeared,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null, UserCredentialsRD? credentials = null,
		bool resolveLinkTos = true) {
		RejectPerCallCredentials(credentials);
		var cts = new CancellationTokenSource();
		var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = Task.Run(async () => {
			try {
				await foreach (var message in _client
								   .SubscribeToAll(FromAll.End, resolveLinkTos, cancellationToken: cts.Token)
								   .Messages.WithCancellation(cts.Token)) {
					established.TrySetResult();
					if (message is not StreamMessage.Event(var resolvedEvent))
						continue;
					try {
						var recorded = ToRecordedEvent(resolvedEvent, _partition);
						if (recorded is not null) {
							eventAppeared(recorded);
						}
					} catch (Exception ex) {
						_logger.TraceException(ex, "An error occurred in the eventAppeared callback");
						subscriptionDropped?.Invoke(SubscriptionDropReasonRD.SubscribingError, ex);
						// return (not break): stop the pump after a handler throw — same contract as *From.
						return;
					}
				}
			} catch (OperationCanceledException ex) {
				established.TrySetResult();
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.UserInitiated, ex);
			} catch (Exception ex) {
				established.TrySetException(ex);
				_logger.TraceException(ex, "An error occurred in subscription callback");
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.ServerError, ex);
			}
		}, cts.Token);
		EnsureEstablished(established.Task, cts);
		return TrackSubscription(cts);
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	public IDisposable SubscribeToAllFrom(PositionRD from, Action<RecordedEventRD> eventAppeared,
		CatchUpSubscriptionSettings? settings = null,
		Action? liveProcessingStarted = null, Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null,
		UserCredentialsRD? credentials = null,
		bool resolveLinkTos = true) {
		RejectPerCallCredentials(credentials);
		var cts = new CancellationTokenSource();
		var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = Task.Run(async () => {
			try {
				await foreach (var message in _client
								   .SubscribeToAll(ToFromAll(from), resolveLinkTos,
									   cancellationToken: cts.Token)
								   .Messages.WithCancellation(cts.Token)) {
					established.TrySetResult();
					switch (message) {
						case StreamMessage.CaughtUp:
							liveProcessingStarted?.Invoke();
							continue;
						case StreamMessage.Event(var resolvedEvent):
							try {
								var recorded = ToRecordedEvent(resolvedEvent, _partition);
								if (recorded is not null) {
									eventAppeared(recorded);
								}
								continue;
							} catch (Exception ex) {
								_logger.TraceException(ex, "An error occurred in the eventAppeared callback");
								subscriptionDropped?.Invoke(SubscriptionDropReasonRD.SubscribingError, ex);
								return;
							}
					}
				}
			} catch (OperationCanceledException ex) {
				established.TrySetResult();
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.UserInitiated, ex);
			} catch (Exception ex) {
				established.TrySetException(ex);
				_logger.TraceException(ex, "An error occurred in subscription callback");
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.ServerError, ex);
			}
		}, cts.Token);
		EnsureEstablished(established.Task, cts);
		return TrackSubscription(cts);
	}

	/// <inheritdoc cref="IStreamStoreConnectionGrpc"/>
	public IDisposable SubscribeToAllFiltered(PositionRD from, Action<RecordedEventRD> eventAppeared,
		StreamStoreEventFilter? filter, Action? liveProcessingStarted = null,
		Action<PositionRD>? checkpointReached = null,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false) {
		var cts = new CancellationTokenSource();
		var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var filterOptions = filter is null ? null : new SubscriptionFilterOptions(ToClientFilter(filter));
		_ = Task.Run(async () => {
			try {
				await foreach (var message in _client
								   .SubscribeToAll(ToFromAll(from), resolveLinkTos,
									   filterOptions, cancellationToken: cts.Token)
								   .Messages.WithCancellation(cts.Token)) {
					established.TrySetResult();
					switch (message) {
						case StreamMessage.CaughtUp:
							liveProcessingStarted?.Invoke();
							continue;
						case StreamMessage.AllStreamCheckpointReached(var position):
							checkpointReached?.Invoke(FromEsdbPosition(position));
							continue;
						case StreamMessage.Event(var resolvedEvent):
							try {
								var recorded = ToRecordedEvent(resolvedEvent, _partition);
								if (recorded is not null) {
									eventAppeared(recorded);
								}
								continue;
							} catch (Exception ex) {
								_logger.TraceException(ex, "An error occurred in the eventAppeared callback");
								subscriptionDropped?.Invoke(SubscriptionDropReasonRD.SubscribingError, ex);
								return;
							}
					}
				}
			} catch (OperationCanceledException ex) {
				established.TrySetResult();
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.UserInitiated, ex);
			} catch (Exception ex) {
				established.TrySetException(ex);
				_logger.TraceException(ex, "An error occurred in subscription callback");
				subscriptionDropped?.Invoke(SubscriptionDropReasonRD.ServerError, ex);
			}
		}, cts.Token);
		EnsureEstablished(established.Task, cts);
		return TrackSubscription(cts);
	}

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToStreamAsync(string stream,
		Func<RecordedEventRD, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default) =>
		SubscribeAsync(token => _client.SubscribeToStream(stream, FromStream.End, resolveLinkTos: true,
			cancellationToken: token), eventAppeared, null, null, subscriptionDropped, cancellationToken);

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToStreamFromAsync(string stream, long? lastCheckpoint,
		Func<RecordedEventRD, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null,
		CancellationToken cancellationToken = default) {
		var from = lastCheckpoint is { } last ? FromStream.After(new EsdbStreamPosition((ulong)last)) : FromStream.Start;
		return SubscribeAsync(token => _client.SubscribeToStream(stream, from, resolveLinkTos: true,
			cancellationToken: token), eventAppeared, liveProcessingStarted, null, subscriptionDropped, cancellationToken);
	}

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToAllAsync(Func<RecordedEventRD, CancellationToken, Task> eventAppeared,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true,
		CancellationToken cancellationToken = default) =>
		SubscribeAsync(token => _client.SubscribeToAll(FromAll.End, resolveLinkTos, cancellationToken: token),
			eventAppeared, null, null, subscriptionDropped, cancellationToken);

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToAllFromAsync(PositionRD from,
		Func<RecordedEventRD, CancellationToken, Task> eventAppeared, Action? liveProcessingStarted = null,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null, bool resolveLinkTos = true,
		CancellationToken cancellationToken = default) =>
		SubscribeToAllFilteredAsync(from, eventAppeared, null, liveProcessingStarted, null, subscriptionDropped,
			resolveLinkTos, cancellationToken);

	/// <inheritdoc/>
	public Task<IDisposable> SubscribeToAllFilteredAsync(PositionRD from,
		Func<RecordedEventRD, CancellationToken, Task> eventAppeared, StreamStoreEventFilter? filter,
		Action? liveProcessingStarted = null, Action<PositionRD>? checkpointReached = null,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped = null, bool resolveLinkTos = false,
		CancellationToken cancellationToken = default) {
		var filterOptions = filter is null ? null : new SubscriptionFilterOptions(ToClientFilter(filter));
		return SubscribeAsync(token => _client.SubscribeToAll(ToFromAll(from), resolveLinkTos,
				filterOptions, cancellationToken: token),
			eventAppeared, liveProcessingStarted, checkpointReached, subscriptionDropped, cancellationToken);
	}

	private async Task<IDisposable> SubscribeAsync(
		Func<CancellationToken, KurrentDBClient.StreamSubscriptionResult> subscribe,
		Func<RecordedEventRD, CancellationToken, Task> eventAppeared,
		Action? liveProcessingStarted,
		Action<PositionRD>? checkpointReached,
		Action<SubscriptionDropReasonRD, Exception?>? subscriptionDropped,
		CancellationToken cancellationToken) {
		ArgumentNullException.ThrowIfNull(eventAppeared);
		cancellationToken.ThrowIfCancellationRequested();
		var cts = new CancellationTokenSource();
		// Read before the pump can finish and dispose the source, after which the token is out of reach.
		var stopping = cts.Token;
		var subscription = new SubscriptionDisposable(cts);
		lock (_subscriptionsLock) {
			// Under the lock Close takes, so a subscription is either among those it ends or refused here.
			ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
			_subscriptions.Add(subscription);
		}

		var established = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = Task.Run(PumpAsync, CancellationToken.None);
		try {
			await EnsureEstablishedAsync(established, EstablishTimeout, cancellationToken).ConfigureAwait(false);
		} catch {
			subscription.Dispose();
			throw;
		}
		return subscription;

		async Task PumpAsync() {
			var reason = SubscriptionDropReasonRD.ServerError;
			Exception? error = null;
			try {
				var live = false;
				await foreach (var message in subscribe(stopping).Messages.WithCancellation(stopping).ConfigureAwait(false)) {
					// The caller may have given up waiting, and is owed no event for a handle it never got.
					if (!established.TrySetResult() && !established.Task.IsCompletedSuccessfully) {
						break;
					}
					reason = SubscriptionDropReasonRD.SubscribingError;
					switch (message) {
						// The store says this again each time a subscription that fell behind catches up.
						case StreamMessage.CaughtUp when !live:
							live = true;
							liveProcessingStarted?.Invoke();
							break;
						case StreamMessage.AllStreamCheckpointReached(var position):
							checkpointReached?.Invoke(FromEsdbPosition(position));
							break;
						case StreamMessage.Event(var resolvedEvent) when ToRecordedEvent(resolvedEvent, _partition) is { } recorded:
							await eventAppeared(recorded, stopping).ConfigureAwait(false);
							break;
					}
					reason = SubscriptionDropReasonRD.ServerError;
				}
			} catch (Exception ex) {
				error = ex;
			}
			if (stopping.IsCancellationRequested) {
				reason = SubscriptionDropReasonRD.UserInitiated;
			}
			lock (_subscriptionsLock) {
				_subscriptions.Remove(subscription);
			}
			subscription.Dispose();

			// True when no handle was handed out: the failure goes to whoever is awaiting one, not to the callback.
			if (established.TrySetException(new InvalidOperationException("Subscription failed to establish.", error)) ||
				!established.Task.IsCompletedSuccessfully) {
				return;
			}
			if (reason != SubscriptionDropReasonRD.UserInitiated) {
				_logger.Error("A subscription ended ({0}): {1}", reason, error?.ToString() ?? "the store closed it");
			}
			try {
				subscriptionDropped?.Invoke(reason, error);
			} catch (Exception ex) {
				_logger.ErrorException(ex, "An error occurred in the subscriptionDropped callback");
			}
		}
	}

	internal static IEventFilter ToClientFilter(StreamStoreEventFilter filter) => filter.Kind switch {
		StreamStoreEventFilter.FilterKind.ExcludeSystemEvents => KurrentDB.Client.EventTypeFilter.ExcludeSystemEvents(),
		StreamStoreEventFilter.FilterKind.EventTypePrefix => KurrentDB.Client.EventTypeFilter.Prefix(filter.Prefixes.ToArray()),
		StreamStoreEventFilter.FilterKind.EventTypeRegex => KurrentDB.Client.EventTypeFilter.RegularExpression(filter.Regex!),
		StreamStoreEventFilter.FilterKind.StreamPrefix => StreamFilter.Prefix(filter.Prefixes.ToArray()),
		StreamStoreEventFilter.FilterKind.StreamRegex => StreamFilter.RegularExpression(filter.Regex!),
		_ => throw new ArgumentOutOfRangeException(nameof(filter))
	};

	private static PositionRD FromEsdbPosition(EsdbPosition position) =>
		new((long)position.CommitPosition, (long)position.PreparePosition);

	private static readonly TimeSpan EstablishTimeout = TimeSpan.FromSeconds(30);

	internal enum EstablishOutcome { Established, Faulted, TimedOut }

	internal static EstablishOutcome AwaitEstablished(Task establishedTask, TimeSpan timeout) {
		try {
			return establishedTask.Wait(timeout) ? EstablishOutcome.Established : EstablishOutcome.TimedOut;
		} catch (AggregateException) {
			return EstablishOutcome.Faulted;
		}
	}

	/// <summary>
	/// Blocks until the subscription pump signals establishment. On
	/// <see cref="EstablishOutcome.TimedOut"/> or <see cref="EstablishOutcome.Faulted"/>, cancels and
	/// disposes <paramref name="cts"/> then throws so callers never receive a live disposable for a
	/// dead subscription.
	/// </summary>
	internal static void EnsureEstablished(Task establishedTask, CancellationTokenSource cts,
		TimeSpan? timeout = null) {
		var outcome = AwaitEstablished(establishedTask, timeout ?? EstablishTimeout);
		if (outcome == EstablishOutcome.Established) {
			return;
		}

		try {
			cts.Cancel();
		} catch (ObjectDisposedException) {
		}
		try {
			cts.Dispose();
		} catch (ObjectDisposedException) {
		}

		if (outcome == EstablishOutcome.TimedOut) {
			throw new TimeoutException(
				$"Subscription was not established within {(timeout ?? EstablishTimeout).TotalSeconds:0} seconds.");
		}

		throw new InvalidOperationException(
			"Subscription failed to establish.",
			establishedTask.Exception?.GetBaseException());
	}

	/// <summary>
	/// Waits for the pump to signal establishment. On a timeout or a cancellation, settles
	/// <paramref name="established"/> with it so that the pump and the caller agree that no handle was
	/// handed out; if the pump settled it first, that outcome stands.
	/// </summary>
	internal static async Task EnsureEstablishedAsync(TaskCompletionSource established, TimeSpan timeout,
		CancellationToken cancellationToken) {
		Exception abandoned;
		try {
			await established.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
			return;
		} catch (TimeoutException) {
			abandoned = new TimeoutException($"Subscription was not established within {timeout.TotalSeconds:0} seconds.");
		} catch (OperationCanceledException ex) {
			abandoned = new OperationCanceledException(ex.Message, ex, cancellationToken);
		}
		established.TrySetException(abandoned);
		await established.Task.ConfigureAwait(false);
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	/// <exception cref="StreamDeletedExceptionRD">The stream is hard-deleted.</exception>
	public void DeleteStream(string stream, long expectedVersion, UserCredentialsRD? credentials = null) {
		RejectPerCallCredentials(credentials);
		try {
			_client.DeleteAsync(stream, ToStreamState(expectedVersion))
				.GetAwaiter().GetResult();
		} catch (KurrentDB.Client.WrongExpectedVersionException ex) {
			throw new WrongExpectedVersionExceptionRD(stream, (int)ex.ActualStreamState.ToInt64(), (int)expectedVersion,
				ex);
		} catch (KurrentDB.Client.StreamDeletedException ex) {
			throw new StreamDeletedExceptionRD(new StreamName(stream), ex);
		}
	}

	/// <inheritdoc cref="IStreamStoreConnection"/>
	/// <exception cref="StreamDeletedExceptionRD">The stream is hard-deleted.</exception>
	public void HardDeleteStream(string stream, long expectedVersion, UserCredentialsRD? credentials = null) {
		RejectPerCallCredentials(credentials);
		try {
			_client.TombstoneAsync(stream, ToStreamState(expectedVersion))
				.GetAwaiter().GetResult();
		} catch (KurrentDB.Client.WrongExpectedVersionException ex) {
			throw new WrongExpectedVersionExceptionRD(stream, (int)ex.ActualStreamState.ToInt64(), (int)expectedVersion,
				ex);
		} catch (KurrentDB.Client.StreamDeletedException ex) {
			throw new StreamDeletedExceptionRD(new StreamName(stream), ex);
		}
	}

	/// <inheritdoc/>
	/// <exception cref="StreamDeletedExceptionRD">The stream is hard-deleted.</exception>
	public Task DeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		DeleteAsync(stream, expectedVersion, cancellationToken, (state, token) =>
			_client.DeleteAsync(stream, state, cancellationToken: token));

	/// <inheritdoc/>
	/// <exception cref="StreamDeletedExceptionRD">The stream is hard-deleted.</exception>
	public Task HardDeleteStreamAsync(string stream, long expectedVersion, CancellationToken cancellationToken = default) =>
		DeleteAsync(stream, expectedVersion, cancellationToken, (state, token) =>
			_client.TombstoneAsync(stream, state, cancellationToken: token));

	private static async Task DeleteAsync(string stream, long expectedVersion, CancellationToken cancellationToken,
		Func<StreamState, CancellationToken, Task> delete) {
		cancellationToken.ThrowIfCancellationRequested();
		try {
			await delete(ToStreamState(expectedVersion), cancellationToken).ConfigureAwait(false);
		} catch (KurrentDB.Client.WrongExpectedVersionException ex) {
			throw new WrongExpectedVersionExceptionRD(stream, (int)ex.ActualStreamState.ToInt64(), (int)expectedVersion,
				ex);
		} catch (KurrentDB.Client.StreamDeletedException ex) {
			throw new StreamDeletedExceptionRD(new StreamName(stream), ex);
		} catch (Exception ex) when (IsCancellation(ex, cancellationToken)) {
			throw new OperationCanceledException(ex.Message, ex, cancellationToken);
		}
	}

	private static EsdbEventData ToEventData(EventDataRD eventData) =>
		new(Uuid.FromGuid(eventData.EventId), eventData.EventType,
			eventData.Data,
			eventData.Metadata,
			eventData.IsJson ? "application/json" : "application/octet-stream");

	/// <summary>
	/// Maps a KurrentDB resolved delivery to a ReactiveDomain <see cref="RecordedEvent"/>, tagging
	/// link-resolved deliveries as <see cref="ProjectedEvent"/> and carrying <see cref="RecordedEvent.Position"/>
	/// when the backend supplies <c>OriginalPosition</c>. Returns null when the resolved event is missing
	/// (deleted/scavenged link target).
	/// </summary>
	internal static RecordedEventRD? ToRecordedEvent(ResolvedEvent resolvedEvent) =>
		ToRecordedEvent(resolvedEvent, partition: null);

	internal static RecordedEventRD? ToRecordedEvent(ResolvedEvent resolvedEvent, string? partition) {
		// KurrentDB annotates Event as non-null, but it can be null for deleted/scavenged link targets.
		EventRecord? evt = resolvedEvent.Event;
		if (evt is null) {
			return null;
		}

		var createdEpoch = ((DateTimeOffset)evt.Created).ToUnixTimeMilliseconds();
		var position = resolvedEvent.OriginalPosition is { } p
			? new PositionRD((long)p.CommitPosition, (long)p.PreparePosition)
			: (PositionRD?)null;

		if (resolvedEvent.Link is not null) {
			return new ProjectedEvent(
				Unqualify(resolvedEvent.Link.EventStreamId, partition),
				evt.EventNumber.ToInt64(),
				Unqualify(evt.EventStreamId, partition),
				evt.EventId.ToGuid(),
				resolvedEvent.OriginalEventNumber.ToInt64(),
				evt.EventType,
				evt.Data.ToArray(),
				evt.Metadata.ToArray(),
				evt.ContentType == "application/json",
				evt.Created,
				createdEpoch,
				position);
		}

		return new RecordedEventRD(Unqualify(evt.EventStreamId, partition), evt.EventId.ToGuid(),
			resolvedEvent.OriginalEventNumber.ToInt64(),
			evt.EventType,
			evt.Data.ToArray(),
			evt.Metadata.ToArray(),
			evt.ContentType == "application/json",
			evt.Created,
			createdEpoch,
			position);
	}

	/// <summary>
	/// A partition-qualified name as this connection's callers know it: a leading
	/// <c>{partition}.</c> is stripped, inside the <c>$ce-</c> and <c>$$</c> markers where a host
	/// qualifies after them, and system names are left alone. The inverse of the StreamStore host's
	/// client-facing qualification, so a name read back matches the name sent.
	/// </summary>
	internal static string Unqualify(string name, string? partition) {
		if (partition is null) {
			return name;
		}

		if (name.StartsWith("$$", StringComparison.Ordinal)) {
			return "$$" + Unqualify(name[2..], partition);
		}

		if (name.StartsWith("$ce-", StringComparison.Ordinal)) {
			return "$ce-" + Strip(name[4..], partition);
		}

		return name.StartsWith('$') ? name : Strip(name, partition);

		static string Strip(string value, string partition) =>
			value.StartsWith(partition, StringComparison.Ordinal)
			&& value.Length > partition.Length
			&& value[partition.Length] == '.'
				? value[(partition.Length + 1)..]
				: value;
	}

	private static EsdbPosition ToEsdbPosition(PositionRD position) =>
		new((ulong)position.CommitPosition, (ulong)position.PreparePosition);

	/// <summary>
	/// <see cref="PositionRD.Start"/> replays the whole log, <see cref="PositionRD.End"/> subscribes
	/// live-only, and any other position resumes after the entry it names.
	/// </summary>
	private static FromAll ToFromAll(PositionRD from) =>
		from.CompareTo(PositionRD.Start) == 0 ? FromAll.Start
		: from.CompareTo(PositionRD.End) == 0 ? FromAll.End
		: FromAll.After(ToEsdbPosition(from));

	private static StreamState ToStreamState(long expectedVersion) {
		ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, -2);

		return expectedVersion switch {
			-2 => StreamState.Any,
			-1 => StreamState.NoStream,
			>= 0L => StreamState.StreamRevision((ulong)expectedVersion),
			_ => throw new UnreachableException()
		};
	}

	private sealed class SubscriptionDisposable(CancellationTokenSource cts) : IDisposable {
		private int _disposed;

		public void Dispose() {
			if (Interlocked.Exchange(ref _disposed, 1) != 0) {
				return;
			}
			try {
				cts.Cancel();
			} catch (ObjectDisposedException) {
			}
			try {
				cts.Dispose();
			} catch (ObjectDisposedException) {
			}
		}
	}
}
