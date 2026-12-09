namespace Futaba;

internal enum SourceObjectType {
	Empty = 0,
	SourceFile,

	/// <summary>
	/// Values after this are unwatched and thus have special disposal concerns
	/// </summary>
	UnwatchedTypes,
	Macro,
}

internal unsafe abstract class SourceObject : IDisposable {
	protected const int BufferPadding = 32;
	public abstract string ObjectName { get; }
	protected char* _allocBlock;
	public char* SourceStart { get; protected set; }
	public char* SourceEnd { get; protected set; }
	public abstract string? DirectoryName { get; }
	internal abstract SourceObjectType SourceType { get; }
	protected bool _disposed = false;

	~SourceObject() {
		Dispose(false);
	}

	protected void ApplyPadding() {
		// add some padding to obviate bounds checking
		new Span<char>(SourceEnd, BufferPadding).Fill(BadChar);
		new Span<char>(_allocBlock, BufferPadding).Fill(BadChar);
	}

	protected static char* Allocate(int length) {
		return NativeMemory.AllocNice<char>(length + BufferPadding * 2);
	}

	/// <inheritdoc/>
	public virtual void Dispose() {
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	protected virtual void Dispose(bool disposing) {
		if (_disposed) return;

		if (_allocBlock != default) {
			NativeMemory.AlignedFree(_allocBlock);
		}

		if (disposing) {
			DisposeResources();
		}

		_disposed = true;
	}

	protected abstract void DisposeResources();
}
