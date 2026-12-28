using System.Diagnostics.CodeAnalysis;
using ReactiveDomain.Messaging;

// ReSharper disable once CheckNamespace
namespace ReactiveDomain.Foundation;

/// <summary>Finds out whether a connection can be awaited, for components built over one that may only block.</summary>
internal static class AwaitableConnection {
	/// <summary>The connection's asynchronous surface.</summary>
	/// <exception cref="NotSupportedException">It has none; <paramref name="instead"/> is what to call.</exception>
	public static IStreamStoreConnectionAsync Require(IStreamStoreConnection connection, string instead) =>
		connection as IStreamStoreConnectionAsync ?? throw new NotSupportedException(
			$"{connection.GetType().Name} does not implement {nameof(IStreamStoreConnectionAsync)}. Use {instead}.");

	/// <summary>Gets an awaitable reader and listener, or false when the connection does not offer both.</summary>
	public static bool TryGet(IConfiguredConnection configured, string name, Action<IMessage> handle,
		[NotNullWhen(true)] out IStreamReaderAsync? reader, [NotNullWhen(true)] out IListenerAsync? listener) {
		reader = null;
		listener = null;
		if (configured.Connection is not IStreamStoreConnectionAsync)
			return false;
		try {
			reader = configured.GetAsyncReader(name, handle);
			listener = configured.GetAsyncListener(name);
			return true;
		} catch (NotSupportedException) {
			// How an implementation that provides only the blocking members says so.
			reader?.Dispose();
			reader = null;
			return false;
		}
	}
}
