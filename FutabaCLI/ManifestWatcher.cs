using System.Runtime.InteropServices;

namespace FutabaCLI;

internal sealed class ManifestWatcher : IDisposable {
	private readonly Dictionary<string, ManifestFile?> _files = [];
	public string DirectoryPath { get; }
	private readonly FileSystemWatcher _watcher;
	private readonly Lock _fileLock = new();
	private bool _disposed;
	private bool _hadError = false;

	public bool Enabled {
		get => _watcher.EnableRaisingEvents;
		set => _watcher.EnableRaisingEvents = value;
	}

	public ManifestWatcher(string directory) {
		DirectoryPath = directory;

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

	public event FileSystemEventHandler? SourceChange {
		add {
			lock (_fileLock) {
				_filesChanged += value;
			}
		}
		remove {
			lock (_fileLock) {
				_filesChanged -= value;
			}
		}
	}

	private void Strobe(string path, FileSystemEventArgs e) {
		FileSystemEventHandler? handler = null;

		lock (_fileLock) {
			if (_files.TryGetValue(path, out var file)) {
				if (file is not null) {
					file.Change |= e.ChangeType;

					if (file.RaisesEvents) {
						handler = _filesChanged;
					}
				} else {
					handler = _filesChanged;
				}
			}
		}

		handler?.Invoke(this, e);
	}

	private void OnRename(object sender, RenamedEventArgs e) {
		Strobe(e.OldFullPath, e);
		Strobe(e.FullPath, e);
	}

	private void OnError(object sender, ErrorEventArgs e) {
		FileSystemEventHandler? handler;

		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			_watcher.EnableRaisingEvents = false;
			_watcher.InternalBufferSize = 32768;
			_watcher.EnableRaisingEvents = true;
			handler = _filesChanged;
			_hadError = true;
		}

		handler?.Invoke(this, new(WatcherChangeTypes.All, DirectoryPath, null));
	}

	private void OnAnyChange(object sender, FileSystemEventArgs e) {
		Strobe(e.FullPath, e);
	}

	public void WatchFile(ManifestFile file) {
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

			_ = ref CollectionsMarshal.GetValueRefOrAddDefault(_files, name, out _);
		}
	}

	public void Clean() {
		lock (_fileLock) {
			if (_disposed) {
				return;
			}

			if (_files.Count is 0) {
				Enabled = false;

			} else {
				_files.Clear();
				Enabled = true;
			}
		}
	}

	public bool Revalidate() {
		lock (_fileLock) {
			if (_disposed) {
				return false;
			}

			if (_files.Count is 0) {
				_hadError = false;
				Enabled = false;
				return true;

			} else if (_hadError) {
				foreach (ManifestFile? file in _files.Values) {
					file?.Invalidate();
				}

				_hadError = false;

				return false;

			} else {
				return true;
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
