using Microsoft.Win32.SafeHandles;

namespace FutabaCLI;

internal enum FileRefreshResult {
	Unchanged,
	Good,
	Bad,
}

internal interface IManifestFileFactory<TSelf> where TSelf : ManifestFile, IManifestFileFactory<TSelf> {
	public static abstract TSelf TryCreate(string path, out FileRefreshResult result);
}

internal abstract class ManifestFile : IDisposable {
	public string? Error { get; protected set; } = null;
	public string FileName { get; }
	public string? DirectoryName { get; }
	public SafeFileHandle? Handle {
		get;
		protected set;
	}

	// some files are write only, so we don't care if they change
	// and we don't want to get an incremental change from our own writes
	public virtual bool RaisesEvents => true;

	public bool NeedsReloading { get; protected set; } = true;
	public WatcherChangeTypes Change { get; set; } = WatcherChangeTypes.Created;
	public FileRefreshResult LastResult { get; protected set; } = FileRefreshResult.Bad;

	protected bool _disposed = false;

	public void Invalidate() {
		if (_disposed) return;

		NeedsReloading = true;
		LastResult = FileRefreshResult.Bad;
		Change = WatcherChangeTypes.All;
	}

	protected ManifestFile(string path) {
		Handle = TryOpenHandle(path, out _);
		FileName = Path.GetFullPath(path);
		DirectoryName = Path.GetDirectoryName(FileName);
	}

	protected ManifestFile(string path, SafeFileHandle? handle) {
		Handle = handle;
		FileName = Path.GetFullPath(path);
		DirectoryName = Path.GetDirectoryName(FileName);
	}

	protected static SafeFileHandle? TryOpenHandle(string path, out string? error) {
		try {
			SafeFileHandle ret = File.OpenHandle(path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable,
				FileOptions.SequentialScan
			);
			error = null;
			return ret;

		} catch (Exception e) {
			error = e.Message;
			return null;
		}
	}

	protected static SafeFileHandle? TryOpenOrCreateHandle(string path, out string? error) {
		try {
			SafeFileHandle ret = File.OpenHandle(path,
				FileMode.OpenOrCreate,
				FileAccess.ReadWrite,
				FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable,
				FileOptions.SequentialScan
			);
			error = null;
			return ret;

		} catch (Exception e) {
			error = e.Message;
			return null;
		}
	}

	protected virtual bool RevalidateHandle([NotNullWhen(true)] out SafeFileHandle? handle) {
		var change = Change;

		if (change.HasFlag(WatcherChangeTypes.Renamed) ||
			change.HasFlag(WatcherChangeTypes.Deleted) ||
			change.HasFlag(WatcherChangeTypes.Created)) {

			handle = TryOpenHandle(FileName, out var error);
			Error = error;
			NeedsReloading = true;
			return handle is not null;

		} else if (Handle is not null) {
			NeedsReloading = change != default;

			handle = Handle;
			Error = null;
			return true;
		}

		NeedsReloading = true;
		handle = null;
		Error = "Invalid file handle.";
		return false;
	}

	public abstract FileRefreshResult Refresh();

	~ManifestFile() {
		Dispose(false);
	}

	/// <inheritdoc cref="IDisposable.Dispose()"/>
	public void Dispose() {
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	/// <inheritdoc cref="IDisposable.Dispose()"/>
	public void Dispose(bool disposing) {
		if (_disposed) return;

		try {
			Subdispose(disposing);

		} finally {
			if (disposing) {
				Handle?.Dispose();
			}

			Handle = null;
		}

		_disposed = true;
	}

	protected abstract void Subdispose(bool disposing);
}
