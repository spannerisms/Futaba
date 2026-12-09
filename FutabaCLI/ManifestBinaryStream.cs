using Microsoft.Win32.SafeHandles;

namespace FutabaCLI;

internal class ManifestBinaryStream : ManifestFile, IManifestFileFactory<ManifestBinaryStream> {
	public override bool RaisesEvents => false;

	public FileStream? Stream { get; private set; } = null;
	private ManifestBinaryStream(string path, SafeFileHandle? handle) : base(path, handle) { }

	public static ManifestBinaryStream TryCreate(string path, out FileRefreshResult result) {
		SafeFileHandle? handle = TryOpenOrCreateHandle(path, out string? error);

		ManifestBinaryStream ret = new(path, handle) {
			Error = error
		};

		if (error is null && handle is not null) {
			result = ret.Refresh();
		} else {
			result = FileRefreshResult.Bad;
		}

		return ret;
	}

	public override FileRefreshResult Refresh() {
		if (!RevalidateHandle(out var newHandle)) {
			newHandle?.Dispose();

		} else {
			Change = default;

			if (ReferenceEquals(newHandle, Handle)) {
				if (Stream is null) {
					SafeFileHandle wrapper = new(Handle.DangerousGetHandle(), false);
					Stream = new(wrapper, FileAccess.ReadWrite);
				}

				return LastResult = FileRefreshResult.Unchanged;
			}

			Stream? oldStream = Stream;
			SafeFileHandle? oldHandle = Handle;

			Handle = newHandle;

			try {
				SafeFileHandle wrapper = new(Handle.DangerousGetHandle(), false);
				Stream = new(wrapper, FileAccess.ReadWrite);

				return LastResult = FileRefreshResult.Good;

			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				Error = e.Message;

			} finally {
				oldStream?.Dispose();
				oldHandle?.Dispose();
			}
		}

		Stream?.Dispose();
		Stream = null;

		Handle?.Dispose();
		Handle = null;

		return LastResult = FileRefreshResult.Bad;
	}

	protected override bool RevalidateHandle([NotNullWhen(true)] out SafeFileHandle? handle) {
		var change = Change;

		if (change.HasFlag(WatcherChangeTypes.Renamed) ||
			change.HasFlag(WatcherChangeTypes.Deleted) ||
			change.HasFlag(WatcherChangeTypes.Created)) {

			handle = TryOpenOrCreateHandle(FileName, out var error);
			Error = error;
			return handle is not null;

		} else if (Handle is not null) {
			handle = Handle;
			Error = null;
			return true;
		}

		handle = null;
		Error = "Invalid file handle.";
		return false;
	}

	protected override void Subdispose(bool disposing) {
		if (disposing) {
			Stream?.Dispose();
			Stream = null;
		}
	}
}
