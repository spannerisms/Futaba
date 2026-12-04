using Microsoft.Win32.SafeHandles;

namespace Futaba;

/// <summary>
/// Represents an assembly source file.
/// </summary>
internal unsafe sealed class SourceFile : SourceObject, IWatchedFile, IWatchedFileFactory<SourceFile> {
	public SafeFileHandle? Handle { get; private set; }
	public string FileName { get; }
	internal string ShortName { get; init; }
	public override string ObjectName => ShortName;
	public override string? DirectoryName { get; }
	public DateTime LastLoaded { get; private set; } = default;
	public string? Error { get; private set; } = null;
	public int Length { get; private set; } = 0;
	public WatcherChangeTypes Change { get; set; }
	public bool WasUsed { get; set; } = false;
	internal override SourceObjectType SourceType => SourceObjectType.SourceFile;
	bool IWatchedFile.Disposed => _disposed;

	/// <summary>
	/// Creates a new source file container.
	/// </summary>
	private SourceFile(string path, SafeFileHandle? handle) {
		Handle = handle;
		ShortName = Path.GetFileName(path);
		FileName = Path.GetFullPath(path);
		DirectoryName = Path.GetDirectoryName(FileName);
	}

	public CharSpan AsSpan() {
		return new CharSpan(SourceStart, Length);
	}

	public static SourceFile TryCreate(string path) {
		SafeFileHandle? handle = IWatchedFile.TryOpenHandle(path, out string? error);

		SourceFile ret = new(path, handle) {
			Error = error
		};

		if (error is null && handle is not null) {
			ret.Refresh();
		}

		return ret;
	}

	public void Refresh() {
		if (!IWatchedFile.RevalidateHandle(this, out var newHandle, out var error)) {
			Error = error;
			newHandle?.Dispose();
			Handle?.Dispose();
			Handle = null;

		} else {
			bool reload;

			DateTime lastLoad = File.GetLastWriteTimeUtc(newHandle);

			if (!ReferenceEquals(newHandle, Handle)) {
				reload = true;
				Handle?.Dispose();
				Handle = newHandle;

			} else {
				reload = LastLoaded != lastLoad;
			}

			Change = default;

			if (reload) {
				try {
					SafeFileHandle wrapper = new(newHandle.DangerousGetHandle(), false);
					using FileStream fstream = new(wrapper, FileAccess.Read);
					using StreamReader ftext = new(fstream);

					fstream.Position = 0;

					int length = (int) fstream.Length; // this should be good enough to handle encoding

					int bufferLen = length + (BufferPadding * 2);

					if (_allocBlock == default) {
						_allocBlock = NativeMemory.AllocNice<char>(bufferLen);

					} else {
						_allocBlock = NativeMemory.ReAllocNice(_allocBlock, bufferLen);
					}

					SourceStart = _allocBlock + BufferPadding;

					Length = ftext.Read(new Span<char>(SourceStart, length));
					SourceEnd = SourceStart + Length;

					ApplyPadding();
					Error = null;
					LastLoaded = lastLoad;
					return;

				} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
					Error = e.Message;
				}
			} else {
				Error = null;
				return;
			}
		}

		NativeMemory.AlignedFree(_allocBlock);

		_allocBlock = default;
		SourceStart = default;
		SourceEnd = default;

		Length = 0;
	}

	public override string ToString() {
		return $"File: {ShortName}";
	}

	protected override void DisposeResources() {
		Handle?.Dispose();
	}

	internal static readonly SourceObject Empty = new EmptySource();
}

/// <summary>
/// Represents a missing source object.
/// </summary>
file sealed class EmptySource : SourceObject {
	internal override SourceObjectType SourceType => SourceObjectType.Empty;
	public override string ObjectName => string.Empty;
	public override string? DirectoryName => null;

	internal EmptySource() {
		_disposed = true;
	}

	public override string ToString() {
		return "NULL";
	}

	public override void Dispose() {
		// do nothing, since this has nothing allocated to it
	}

	protected override void DisposeResources() {
		// do nothing
	}
}
