namespace Futaba;

partial class Assembler {
	/// <summary>
	/// Occurs when any change is discovered in any source file.
	/// Multiple events may be fired per assembly.
	/// </summary>
	public event FileSystemEventHandler? SourceChange {
		add => _filesChanged += value;
		remove => _filesChanged -= value;
	}

	[return: NotNullIfNotNull(nameof(directoryName))]
	private FileWatcher? GetWatcher(string? directoryName) {
		if (directoryName is null) {
			return null;
		}

		ref var watcher = ref CollectionsMarshal.GetValueRefOrAddDefault(_watchedFiles, directoryName, out _);

		if (watcher is null) {
			watcher = new(directoryName);
			watcher.SourceChange += RaiseSourceChangeEvent;

		} else {
			watcher.Enabled = true;
		}

		return watcher;
	}

	private void RaiseSourceChangeEvent(object sender, FileSystemEventArgs e) {
		if (_disposed) {
			return;
		}

		_filesChanged?.Invoke(this, e);
	}

	/// <remarks>
	/// <see cref="TryAssembly"/> <see langword="finally"/> handles all necessary file disposal
	/// </remarks>
	private bool TryGetWatchedFile<T>(Dictionary<string, T> dictionary, string path, [NotNullWhen(true)] out T? file)
		where T : class, IWatchedFile, IWatchedFileFactory<T> {

		if (TryGetFileName(path, out var fullPath)) {
			//
			// This adds the disposable instance to a tracking dictionary.
			// It does not need to enter a watcher to be disposed of.
			//
			ref T? fileRef = ref CollectionsMarshal.GetValueRefOrAddDefault(dictionary, fullPath, out _);

			if (fileRef is not null) {
				fileRef.Refresh();

			} else {
				fileRef = T.TryCreate(fullPath);
			}

			if (fileRef.Error is not null) {
				SourceLine errorLine = _currentSourceObject == SourceFile.Empty
					? default
					: CurrentSourceLine;

				Error("Problem loading file", fileRef.Error, errorLine);

				// we still want to watch this path for changes
				GetWatcher(Path.GetDirectoryName(fullPath))?.WatchFile(fullPath);

				file = null;
				return false;
			}

			GetWatcher(fileRef.DirectoryName)?.WatchFile(fileRef);

			fileRef.WasUsed = true;

			file = fileRef;
			return true;

		} else {
			file = null;
			return false;
		}
	}

	internal bool TryGetSource(string path, [NotNullWhen(true)] out SourceFile? file) {
		return TryGetWatchedFile(_loadedFiles, path, out file);
	}

	internal bool TryGetBinary(string path, [NotNullWhen(true)] out SourceBinary? file) {
		return TryGetWatchedFile(_loadedBinaries, path, out file);
	}

	internal bool TryGetFileName(string path, [NotNullWhen(true)] out string? filePath) {
		if (Path.IsPathFullyQualified(path)) {
			filePath = Path.GetFullPath(path);
			return true;

		} else if (_currentSourceObject.DirectoryName is string dir) {
			filePath = Path.GetFullPath(Path.Join(dir, path));
			return true;

		} else {
			Error("Unable to find current directory.");
			filePath = null;
			return false;
		}
	}

	private void ClearWatchedFiles<T>(Dictionary<string, T> dictionary) where T : IWatchedFile {
		_unusedFiles.Clear();

		foreach (var (fileName, fileObj) in dictionary) {
			if (fileObj.WasUsed) {
				fileObj.WasUsed = false;

			} else {
				fileObj.Dispose();
				_unusedFiles.Add(fileName);
			}
		}

		foreach (string filename in _unusedFiles) {
			dictionary.Remove(filename);
		}
	}
}
