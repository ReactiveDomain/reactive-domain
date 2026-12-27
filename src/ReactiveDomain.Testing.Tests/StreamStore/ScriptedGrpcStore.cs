using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using ReactiveDomain.EventStore;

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
	public const string Append = "Append";
	public const string Delete = "Delete";
	public const string Tombstone = "Tombstone";
	public const string BatchAppend = "BatchAppend";

	/// <summary>Answers one RPC, named by its method. The token is the call's own.</summary>
	public required Func<string, CancellationToken, Task<Reply>> Answer { get; init; }

	/// <summary>The body of every unbatched <see cref="Append"/>, as sent, recorded before it is answered.</summary>
	public List<byte[]> AppendsReceived { get; } = [];

	/// <summary>Whether the store advertises batched appends, which the client then uses for every append.</summary>
	public bool SupportsBatchAppend { get; init; }

	public GrpcConnectionWrapper Connect() =>
		new("scripted", new Uri("esdb://127.0.0.1:2113?tls=false"), createHttpMessageHandler: () => this);

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
		var method = request.RequestUri!.Segments[^1];
		// Until the request body is drained the client is still sending; a batched append never ends it.
		if (method != BatchAppend) {
			var body = new MemoryStream();
			await request.Content!.CopyToAsync(body, cancellationToken).ConfigureAwait(false);
			if (method == Append) {
				AppendsReceived.Add(body.ToArray());
			}
		}
		var reply = method == "GetSupportedMethods"
			? Reply.Messages(SupportsBatchAppend ? [BatchAppendFeature()] : [[]])
			: await Answer(method, cancellationToken).ConfigureAwait(false);
		return reply.ToResponse(request);
	}

	private static byte[] BatchAppendFeature() => Message(m =>
		m.Message(1, Message(f => f.String(1, "batchappend").String(2, "event_store.client.streams.streams"))));

	/// <summary>One RPC's messages and final status.</summary>
	internal sealed class Reply {
		private readonly byte[][] _messages;
		private readonly StatusCode _status;
		private readonly (string Key, string Value)[] _trailers;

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
			var body = new MemoryStream();
			// An uncompressed gRPC message: a zero flag, its length, then its bytes.
			Span<byte> prefix = stackalloc byte[5];
			prefix[0] = 0;
			foreach (var message in _messages) {
				BinaryPrimitives.WriteInt32BigEndian(prefix[1..], message.Length);
				body.Write(prefix);
				body.Write(message);
			}
			var response = new HttpResponseMessage(HttpStatusCode.OK) {
				Version = HttpVersion.Version20,
				RequestMessage = request,
				Content = new ByteArrayContent(body.ToArray())
			};
			response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
			response.TrailingHeaders.Add("grpc-status", ((int)_status).ToString());
			foreach (var (key, value) in _trailers) {
				response.TrailingHeaders.Add(key, value);
			}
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
