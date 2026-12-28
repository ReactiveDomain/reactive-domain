using ReactiveDomain.Messaging;
using ReactiveDomain.Messaging.Bus;
using ReactiveDomain.Testing;
using Xunit;

namespace ReactiveDomain.Foundation.Tests;

// ReSharper disable once InconsistentNaming
public sealed class when_wrapping_a_read_models_event_stream : IClassFixture<StreamStoreConnectionFixture> {
	private readonly IConfiguredConnection _connection;

	public when_wrapping_a_read_models_event_stream(StreamStoreConnectionFixture fixture) {
		fixture.Connection.Connect();
		_connection = new ConfiguredConnection(
			fixture.Connection,
			new PrefixedCamelCaseStreamNameBuilder(nameof(when_wrapping_a_read_models_event_stream)),
			new JsonMessageSerializer());
	}

	[Fact]
	public void a_subscription_through_the_base_type_is_wrapped() {
		using var guarding = new GuardingModel(_connection);
		ReadModelBase model = guarding;
		model.EventStream.Subscribe(new AdHocHandler<GuardTestEvent>(_ => throw new InvalidOperationException("boom")));

		model.DirectApply(new GuardTestEvent());

		Assert.Equal("boom", guarding.Caught?.Message);
	}

	public record GuardTestEvent : Event;

	private sealed class GuardingModel : ReadModelBase {
		private readonly Guard _guard;

		public GuardingModel(IConfiguredConnection connection) : base(nameof(GuardingModel), connection) =>
			_guard = new Guard(base.EventStream);

		public override ISubscriber EventStream => _guard;

		public Exception? Caught => _guard.Caught;
	}

	private sealed class Guard(ISubscriber inner) : ISubscriber {
		public Exception? Caught { get; private set; }

		public IDisposable Subscribe<T>(IHandle<T> handler, bool includeDerived = true) where T : class, IMessage =>
			inner.Subscribe(new AdHocHandler<T>(message => {
				try {
					handler.Handle(message);
				} catch (Exception ex) {
					Caught = ex;
				}
			}), includeDerived);

		public IDisposable SubscribeToAll(IHandle<IMessage> handler) => throw new NotSupportedException();
		public void Unsubscribe<T>(IHandle<T> handler) where T : class, IMessage => throw new NotSupportedException();
		public bool HasSubscriberFor<T>(bool includeDerived = false) where T : class, IMessage => throw new NotSupportedException();
	}
}
