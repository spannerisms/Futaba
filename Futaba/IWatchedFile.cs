using Microsoft.Win32.SafeHandles;

namespace Futaba;

internal interface IWatchedFileFactory<T> where T : class, IWatchedFile {
	public static abstract T TryCreate(string path);
}

internal interface IWatchedFile : IDisposable {
	/// <summary>
	/// The full path of this file.
	/// </summary>
	public string FileName { get; }

	public string? DirectoryName { get; }

	public SafeFileHandle? Handle { get; }
	public string? Error { get; }

	public WatcherChangeTypes Change { get; set; }
	public bool NeedsReloading { get; set; }
	public bool WasUsed { get; set; }
	public bool Disposed { get; }

	public abstract void Refresh();

	internal static SafeFileHandle? TryOpenHandle(string path, out string? error) {
		try {
			SafeFileHandle ret = File.OpenHandle(path,
				FileMode.Open,
				FileAccess.Read,
				FileShare.ReadWrite | FileShare.Delete | FileShare.Inheritable,
				FileOptions.SequentialScan
			);
			error = null;
			return ret;

		} catch (FileNotFoundException) {
			error = $"File {Path.GetFileName(path)} does not exist.";
			return null;

		} catch (Exception e) when (e is IOException or NotSupportedException or ArgumentException or UnauthorizedAccessException) {
			error = e.Message;
			return null;
		}
	}

	internal static bool RevalidateHandle(IWatchedFile file, [NotNullWhen(true)] out SafeFileHandle? handle, [NotNullWhen(false)] out string? error) {
		var change = file.Change;

		if (change.HasFlag(WatcherChangeTypes.Renamed) ||
			change.HasFlag(WatcherChangeTypes.Deleted) ||
			change.HasFlag(WatcherChangeTypes.Created)) {
			string path = file.FileName;

			handle = TryOpenHandle(path, out error);
			file.NeedsReloading = true;
			return handle is not null;

		} else if (file.Handle is not null) {
			file.NeedsReloading = change != default;
			handle = file.Handle;
			error = null;
			return true;
		}

		file.NeedsReloading = true;
		handle = null;
		error = "Invalid file handle.";
		return false;
	}

}
