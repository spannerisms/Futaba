using Microsoft.Win32.SafeHandles;

namespace FutabaCLI;

internal sealed class ManifestBinary : ManifestFile, IManifestFileFactory<ManifestBinary> {
	public byte[]? Data { get; set; }

	private ManifestBinary(string path, SafeFileHandle? handle) : base(path, handle) { }

	public static ManifestBinary TryCreate(string path, out FileRefreshResult result) {
		SafeFileHandle? handle = TryOpenHandle(path, out string? error);

		ManifestBinary ret = new(path, handle) {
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
			Data = null;
			newHandle?.Dispose();
			Handle?.Dispose();
			Handle = null;

		} else {
			Change = default;

			bool reload;

			DateTime lastLoad = File.GetLastWriteTimeUtc(newHandle);

			if (!ReferenceEquals(newHandle, Handle)) {
				reload = true;
				Handle?.Dispose();
				Handle = newHandle;

			} else {
				reload = LastLoaded != lastLoad;
			}

			if (reload) {
				try {
					SafeFileHandle wrapper = new(Handle.DangerousGetHandle(), false);
					using FileStream fstream = new(wrapper, FileAccess.Read);

					int length = (int) fstream.Length;

					if (Data is null || Data.Length != length) {
						Data = GC.AllocateUninitializedArray<byte>(length);
					}

					fstream.ReadExactly(Data);
					Error = null;
					LastLoaded = lastLoad;
					return LastResult = FileRefreshResult.Good;

				} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
					Error = e.Message;
				}
			} else {
				Error = null;
				return LastResult = FileRefreshResult.Unchanged;
			}
		}

		Data = null;
		return LastResult = FileRefreshResult.Bad;
	}

	protected override void Subdispose(bool disposing) {
		Data = null;
	}
}
