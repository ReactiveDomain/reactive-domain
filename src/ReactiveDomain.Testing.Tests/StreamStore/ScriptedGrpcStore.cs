using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using ReactiveDomain.EventStore;
using Xunit;

namespace ReactiveDomain.Testing.Tests.StreamStore;

/// <summary>
/// The far end of a <see cref="GrpcConnectionWrapper"/> with no server and no socket: each RPC is
/// answered by <see cref="Answer"/>, so a test decides what the store says and when.
/// </summary>
/// <remarks>
/// The client's protocol types are internal, so replies are encoded by field number from KurrentDB's
/// <c>streams.proto</c>. An RPC <see cref="Answer"/> does not expect should throw, which fails the call.
/// </remarks>
internal sealed class ScriptedGrpcStore : HttpMessageHandler {
	public const string Read = "Read";
	/// <summary>A <see cref="Read"/> RPC that asks for a subscription.</summary>
	public const string Subscribe = "Subscribe";
	public const string Append = "Append";
	public const string Delete = "Delete";
	public const string Tombstone = "Tombstone";
	public const string BatchAppend = "BatchAppend";

	/// <summary>Answers one RPC, named by its method. The token is the call's own.</summary>
	public required Func<string, CancellationToken, Task<Reply>> Answer { get; init; }

	/// <summary>The body of every unbatched <see cref="Append"/>, as sent, recorded before it is answered.</summary>
	public List<byte[]> AppendsReceived { get; } = [];

	/// <summary>The body of every <see cref="Subscribe"/>, as sent, recorded before it is answered.</summary>
	public List<byte[]> SubscribesReceived { get; } = [];

	/// <summary>Whether the store advertises batched appends, which the client then uses for every append.</summary>
	public bool SupportsBatchAppend { get; init; }

	public GrpcConnectionWrapper Connect(TimeSpan? readTimeout = null) =>
		new("scripted", new Uri("esdb://127.0.0.1:2113?tls=false"), createHttpMessageHandler: () => this) {
			ReadTimeout = readTimeout ?? TimeSpan.FromSeconds(30)
		};

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
		var method = request.RequestUri!.Segments[^1];
		// Until the request body is drained the client is still sending; a batched append never ends it.
		if (method != BatchAppend) {
			var body = new MemoryStream();
			await request.Content!.CopyToAsync(body, cancellationToken).ConfigureAwait(false);
			if (method == Append) {
				AppendsReceived.Add(body.ToArray());
			}
			if (method == Read && AsksForSubscription(body.ToArray())) {
				method = Subscribe;
				lock (SubscribesReceived) {
					SubscribesReceived.Add(body.ToArray());
				}
			}
		}
		var reply = method == "GetSupportedMethods"
			? Reply.Messages(SupportsBatchAppend ? [BatchAppendFeature()] : [[]])
			: await Answer(method, cancellationToken).ConfigureAwait(false);
		return reply.ToResponse(request);
	}

	private static bool AsksForSubscription(byte[] request) {
		const int subscriptionField = 6;
		// Past the five-byte gRPC prefix, the request's only field is its options.
		var message = new CodedInputStream(request, 5, request.Length - 5);
		Assert.Equal(1, WireFormat.GetTagFieldNumber(message.ReadTag()));
		var options = message.ReadBytes().CreateCodedInput();
		uint tag;
		while ((tag = options.ReadTag()) != 0) {
			if (WireFormat.GetTagFieldNumber(tag) == subscriptionField) {
				return true;
			}
			options.SkipLastField();
		}
		return false;
	}

	private static byte[] BatchAppendFeature() => Message(m =>
		m.Message(1, Message(f => f.String(1, "batchappend").String(2, "event_store.client.streams.streams"))));

	private static byte[] Framed(byte[] message) {
		// An uncompressed gRPC message: a zero flag, its length, then its bytes.
		var framed = new byte[5 + message.Length];
		BinaryPrimitives.WriteInt32BigEndian(framed.AsSpan(1), message.Length);
		message.CopyTo(framed, 5);
		return framed;
	}

	private static HttpResponseMessage Respond(HttpRequestMessage request, HttpContent content) {
		var response = new HttpResponseMessage(HttpStatusCode.OK) {
			Version = HttpVersion.Version20,
			RequestMessage = request,
			Content = content
		};
		response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
		return response;
	}

	private static void End(HttpResponseMessage response, StatusCode status, (string Key, string Value)[] trailers) {
		response.TrailingHeaders.Add("grpc-status", ((int)status).ToString());
		foreach (var (key, value) in trailers) {
			response.TrailingHeaders.Add(key, value);
		}
	}

	/// <summary>A reply that stays open, as a subscription's does, until the test ends it.</summary>
	internal sealed class OpenReply {
		private readonly Body _body = new();
		private HttpResponseMessage? _response;

		/// <summary>The reply to hand back from <see cref="Answer"/>.</summary>
		public Reply Reply => new(this);

		/// <summary>Completes when the client lets go of the call.</summary>
		public Task LetGo => _body.LetGo.Task;

		/// <summary>Sends messages, each waiting until the client has read the one before the last.</summary>
		public async Task Send(params byte[][] messages) {
			foreach (var message in messages) {
				await _body.Sent.Writer.WriteAsync(Framed(message));
			}
		}

		/// <summary>Ends the reply as the store would, with a status.</summary>
		public void End(StatusCode status) {
			ScriptedGrpcStore.End(_response!, status, []);
			_body.Sent.Writer.Complete();
		}

		public HttpResponseMessage ToResponse(HttpRequestMessage request) =>
			_response = Respond(request, new StreamContent(_body));

		private sealed class Body : Stream {
			private ReadOnlyMemory<byte> _rest;
			public Channel<byte[]> Sent { get; } = Channel.CreateBounded<byte[]>(1);
			public TaskCompletionSource LetGo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

			public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
				if (buffer.IsEmpty) {
					return 0;
				}
				while (_rest.IsEmpty) {
					if (!await Sent.Reader.WaitToReadAsync(cancellationToken)) {
						return 0;
					}
					if (Sent.Reader.TryRead(out var next)) {
						_rest = next;
					}
				}
				var count = Math.Min(buffer.Length, _rest.Length);
				_rest[..count].CopyTo(buffer);
				_rest = _rest[count..];
				return count;
			}

			public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
				ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

			protected override void Dispose(bool disposing) {
				LetGo.TrySetResult();
				base.Dispose(disposing);
			}

			public override bool CanRead => true;
			public override bool CanSeek => false;
			public override bool CanWrite => false;
			public override long Length => throw new NotSupportedException();
			public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
			public override void Flush() { }
			public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
			public override void SetLength(long value) => throw new NotSupportedException();
			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		}
	}

	/// <summary>One RPC's messages and final status.</summary>
	internal sealed class Reply {
		private readonly byte[][] _messages;
		private readonly StatusCode _status;
		private readonly (string Key, string Value)[] _trailers;

		private readonly OpenReply? _open;

		public Reply(OpenReply open) : this([], StatusCode.OK, []) => _open = open;

		private Reply(byte[][] messages, StatusCode status, (string, string)[] trailers) {
			_messages = messages;
			_status = status;
			_trailers = trailers;
		}

		public static Reply Messages(params byte[][] messages) => new(messages, StatusCode.OK, []);

		public static Reply Fault(StatusCode status, params (string Key, string Value)[] trailers) => new([], status, trailers);

		public static Reply WrongExpectedVersion(string stream, long expected, long actual) =>
			Fault(StatusCode.FailedPrecondition, ("exception", "wrong-expected-version"), ("stream-name", stream),
				("expected-version", expected.ToString()), ("actual-version", actual.ToString()));

		public static Reply StreamDeleted(string stream) =>
			Fault(StatusCode.FailedPrecondition, ("exception", "stream-deleted"), ("stream-name", stream));

		public HttpResponseMessage ToResponse(HttpRequestMessage request) {
			if (_open is not null) {
				return _open.ToResponse(request);
			}
			var response = Respond(request, new ByteArrayContent(_messages.SelectMany(Framed).ToArray()));
			End(response, _status, _trailers);
			return response;
		}
	}

	public static byte[] EventRead(string stream, ulong number) => Message(m =>
		m.Message(1, Message(e => e
			.Message(1, Message(r => r
				.Message(1, Message(id => id.String(2, Guid.NewGuid().ToString())))
				.Message(2, StreamIdentifier(stream))
				.Number(3, number)
				.Number(4, number)
				.Number(5, number)
				.Message(6, Message(p => p.String(1, "type").String(2, "Scripted")))
				.Message(6, Message(p => p.String(1, "created").String(2, "1000")))
				.Message(6, Message(p => p.String(1, "content-type").String(2, "application/json")))
				.String(8, "{}")))
			.Number(3, number))));

	/// <summary>A read that resolved to nothing, as a link whose target is gone does.</summary>
	public static byte[] NothingRead() => Message(m => m.Message(1, []));

	public static byte[] StreamNotFound(string stream) => Message(m => m.Message(4, Message(n => n.Message(1, StreamIdentifier(stream)))));

	public static byte[] LastStreamPosition(ulong number) => Message(m => m.Number(6, number));

	public static byte[] Confirmed() => Message(m => m.Message(2, Message(c => c.String(1, "subscription"))));

	public static byte[] CheckpointAt(ulong position) => Message(m => m.Message(3, Message(p => p.Number(1, position).Number(2, position))));

	public static byte[] CaughtUp() => Message(m => m.Message(8, []));

	public static byte[] FellBehind() => Message(m => m.Message(9, []));

	public static byte[] Appended(ulong revision, ulong position) => Message(m =>
		m.Message(1, Message(a => a.Number(1, revision).Message(3, Message(p => p.Number(1, position).Number(2, position))))));

	public static byte[] Deleted() => Message(m => m.Message(1, Message(p => p.Number(1, 1).Number(2, 1))));

	private static byte[] StreamIdentifier(string stream) => Message(m => m.String(3, stream));

	private static byte[] Message(Action<Fields> write) {
		var fields = new Fields();
		write(fields);
		return fields.ToArray();
	}

	private sealed class Fields {
		private readonly MemoryStream _buffer = new();
		private readonly CodedOutputStream _output;

		public Fields() {
			_output = new CodedOutputStream(_buffer);
		}

		public Fields Number(int field, ulong value) {
			_output.WriteTag(field, WireFormat.WireType.Varint);
			_output.WriteUInt64(value);
			return this;
		}

		public Fields String(int field, string value) => Message(field, Encoding.UTF8.GetBytes(value));

		public Fields Message(int field, byte[] value) {
			_output.WriteTag(field, WireFormat.WireType.LengthDelimited);
			_output.WriteBytes(ByteString.CopyFrom(value));
			return this;
		}

		public byte[] ToArray() {
			_output.Flush();
			return _buffer.ToArray();
		}
	}
}
