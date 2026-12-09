namespace Futaba;

internal sealed class FileWatcher : IDisposable {
	// Ignores case insensitivity
	// It's a rare thing, and if you query both "FILE" and "file",
	// and they're the same thing, you can just eat the small I/O overhead
	private readonly Dictionary<string, IWatchedFile?> _files = [];
	private readonly FileSystemWatcher _watcher;

	private readonly Lock _fileLock = new();

	public string DirectoryPath { get; }

	private bool _hadError = false;

	public bool Enabled {
		get => _watcher.EnableRaisingEvents;
		set => _watcher.EnableRaisingEvents = value;
	}

	private bool _disposed;

	public FileWatcher(Assembler assembler, string directory) {
		DirectoryPath = directory;

		_filesChanged = assembler.RaiseSourceChangeEvent;

		_watcher = new(directory, "*.*") {
			IncludeSubdirectories = false,
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
		};

		_watcher.Changed += OnAnyChange;
		_watcher.Deleted += OnAnyChange;
		_watcher.Created += OnAnyChange;
		_watcher.Renamed += OnRename;
		_watcher.Error += OnError;
	}

	private FileSystemEventHandler? _filesChanged;

	private void Strobe(string path, FileSystemEventArgs e) {
		FileSystemEventHandler? handler = null;

		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			if (_files.TryGetValue(path, out var file)) {
				if (file is { Disposed: false }) {
					file.Change |= e.ChangeType;
				}

				handler = _filesChanged;
			}
		}

		handler?.Invoke(this, e);
	}

	private void OnRename(object sender, RenamedEventArgs e) {
		Strobe(e.OldFullPath, e);
		Strobe(e.FullPath, e);
	}

	private void OnAnyChange(object sender, FileSystemEventArgs e) {
		Strobe(e.FullPath, e);
	}

	private void OnError(object sender, ErrorEventArgs e) {
		FileSystemEventHandler? handler;

		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			// TODO not very robust...
			_watcher.EnableRaisingEvents = false;
			_watcher.InternalBufferSize = 32768;
			_watcher.EnableRaisingEvents = true;
			handler = _filesChanged;
			_hadError = true;
		}

		handler?.Invoke(this, new(WatcherChangeTypes.All, DirectoryPath, null));
	}

	public void WatchFile(IWatchedFile file) {
		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			ref var add = ref CollectionsMarshal.GetValueRefOrAddDefault(_files, file.FileName, out _);
			add ??= file;
		}
	}

	public void WatchFile(string name) {
		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			_ = CollectionsMarshal.GetValueRefOrAddDefault(_files, name, out _);
		}
	}

	~FileWatcher() {
		Dispose(false);
	}

	public void Revalidate() {
		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			if (_files.Count is 0) {
				Enabled = false;
				_hadError = false;

			} else {
				if (_hadError) {
					foreach (IWatchedFile? file in _files.Values) {
						if (file is { Disposed: false }) {
							file.Change = WatcherChangeTypes.All;
							file.NeedsReloading = true;
						}
					}

					_hadError = false;
				}

				//
				// Don't dispose when clearing.
				// The Assembler that owns this instance
				// is expected to take care of disposal.
				//
				_files.Clear();

				Enabled = true;
			}
		}
	}

	private void Dispose(bool disposing) {
		lock (_fileLock) {
			if (!_disposed) {
				_watcher.EnableRaisingEvents = false;
				_watcher.Changed -= OnAnyChange;
				_watcher.Deleted -= OnAnyChange;
				_watcher.Created -= OnAnyChange;
				_watcher.Renamed -= OnRename;
				_watcher.Error -= OnError;

				_files?.Clear();
				_filesChanged = null;

				_disposed = true;
			} else {
				disposing = false;
			}
		}

		if (disposing) {
			_watcher.Dispose();
		}

	}

	public void Dispose() {
		Dispose(true);
		GC.SuppressFinalize(this);
	}
}
