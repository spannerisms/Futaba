using Microsoft.Win32.SafeHandles;

namespace FutabaCLI;

internal sealed class ManifestTextStream : ManifestFile, IManifestFileFactory<ManifestTextStream> {
	public override bool RaisesEvents => false;

	private TextWriter? TextWriter {
		get;
		set {
			if (ReferenceEquals(field, value)) {
				return;
			}
			field?.Dispose();
			field = value;
		}
	} = StreamWriter.Null;

	private FileStream? _stream = null;
	private ManifestTextStream(string path, SafeFileHandle? handle) : base(path, handle) { }

	public static ManifestTextStream TryCreate(string path, out FileRefreshResult result) {
		SafeFileHandle? handle = TryOpenOrCreateHandle(path, out string? error);

		ManifestTextStream ret = new(path, handle) {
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
				if (_stream is null) {
					TextWriter = null;

					SafeFileHandle wrapper = new(Handle.DangerousGetHandle(), false);
					_stream = new(wrapper, FileAccess.ReadWrite);
				}

				TextWriter ??= new StreamWriter(_stream, leaveOpen: true);

				return LastResult = FileRefreshResult.Unchanged;
			}

			Stream? oldStream = _stream;
			SafeFileHandle? oldHandle = Handle;

			Handle = newHandle;

			try {
				SafeFileHandle wrapper = new(Handle.DangerousGetHandle(), false);
				_stream = new(wrapper, FileAccess.ReadWrite);

				TextWriter = new StreamWriter(_stream, leaveOpen: true);

				return LastResult = FileRefreshResult.Good;

			} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				Error = e.Message;
				TextWriter = null;

			} finally {
				oldStream?.Dispose();
				oldHandle?.Dispose();
			}
		}

		TextWriter = null;

		_stream?.Dispose();
		_stream = null;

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

	public TextWriter? GetWriter() {
		FileRefreshResult result = Refresh();

		if (result is FileRefreshResult.Bad) {
			return null;
		}

		return TextWriter;
	}

	protected override void Subdispose(bool disposing) {
		if (disposing) {
			TextWriter = null;
			_stream?.Dispose();
			_stream = null;
		}
	}
}
