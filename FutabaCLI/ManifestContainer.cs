using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FutabaCLI;

internal sealed class ManifestContainer : ManifestFile {
	private static readonly Random s_random = new();

	private readonly Dictionary<string, ManifestWatcher> _watchedFiles = [];
	private readonly Dictionary<string, ManifestBinary> _loadedBinaries = [];
	private readonly ManualResetEventSlim _manifestWait = new(false);

	private byte[]? _baseRomData = null;

	private int? _romSize = 0;
	private int _fillStart = 0;
	private bool _explicitSize = false;
	private bool _sizeChanged = false;

	private bool _assemblerNeedsUpdating = true;
	private bool _assemblerIsSeeded = false;

	private readonly Dictionary<string, ArgInfo> _manifestArguments = [];
	private readonly Dictionary<string, Variable> _variables = [];
	private readonly Dictionary<string, FutabaSymbol> _symbols = [];

	private string _manifestContents = string.Empty;

	public bool ManifestGood { get; private set; } = false;
	public bool Incremental { get; private set; }

	// TODO use a different container for this (since they're written to and that breaks tracking)
	private ManifestTextStream? StdOut {
		get;
		set {
			if (ReferenceEquals(field, value)) return;
			field?.Dispose();
			field = value;
		}
	} = null;

	private ManifestTextStream? ErrOut {
		get;
		set {
			if (ReferenceEquals(field, value)) return;
			field?.Dispose();
			field = value;
		}
	} = null;

	private ManifestBinary? BaseRomFile {
		get;
		set {
			if (ReferenceEquals(field, value)) return;
			field?.Dispose();
			field = value;
		}
	} = null;

	private ManifestBinary? DiffRomFile {
		get;
		set {
			if (ReferenceEquals(field, value)) return;
			field?.Dispose();
			field = value;
		}
	} = null;

	public string OutputPath {
		get;
		private set;
	}

	private LoadedItem<Stream>? OutputStream {
		get;
		set {
			if (ReferenceEquals(field, value)) return;
			field?.Dispose();
			field = value;
		}
	} = null;

	private Assembler? Assembler {
		get;
		set {
			if (ReferenceEquals(field, value)) return;
			field?.Dispose();
			field = value;
		}
	} = null;

	private void SomethingChanged(object source, FileSystemEventArgs e) {
		_manifestWait.Set();
	}

	private readonly ManifestWatcher? _myWatcher;
	private ManifestContainer(string path, SafeFileHandle? handle) : base(path, handle) {
		OutputPath = Path.ChangeExtension(FileName, Igarashi.RomExtension);

		_myWatcher = GetWatcher(DirectoryName);

		if (_myWatcher is not null) {
			_myWatcher?.WatchFile(this);
			_myWatcher?.Enabled = true;
		}
	}

	public static ManifestContainer TryCreate(FileInfo file) {
		SafeFileHandle? handle = TryOpenHandle(file.FullName, out string? error);

		ManifestContainer ret = new(file.FullName, handle) {
			Error = error
		};

		return ret;
	}

	public Assembler GetAssembler() {
		if (Assembler is null) {
			throw new InvalidOperationException("Assembler is null.");
		}

		if (!_assemblerIsSeeded) {
			Assembler.SeedRNG(s_random.NextInt64(), s_random.NextInt64());
		}

		ReloadBase();
		return Assembler;
	}

	private void ReloadBase() {
		if (Assembler is null) {
			return;
		}

		if (TryGetBinaryFile("diff", out var diffRomFile, out _)) {
			DiffRomFile = diffRomFile;
		} else {
			DiffRomFile = null;
		}

		if (StdOut is null) {

		}

		Assembler.MessageOut = StdOut?.GetWriter() ?? Console.Out;
		Assembler.ErrorOut = ErrOut?.GetWriter() ?? Console.Error;

		bool needsReload;

		if (TryGetBinaryFile("base", out var baseRomFile, out FileRefreshResult result)) {
			BaseRomFile = baseRomFile;
			needsReload = result is not FileRefreshResult.Unchanged;
		} else {
			needsReload = BaseRomFile is not null;
			BaseRomFile = null;
		}

		if (!(_sizeChanged || needsReload)) {
			return;
		}

		bool forceNullFill = false;
		bool setSize = _explicitSize;

		if (BaseRomFile?.Data is byte[] baseRomData) {
			int allocSize;

			setSize = true;

			if (_romSize is null) {
				allocSize = baseRomData.Length;
				_fillStart = allocSize;

				if (allocSize > Assembler.MaxRomSize) {
					ManifestWarningNoLine("Base ROM file exceeds maximum length. It has been truncated.");
					allocSize = Assembler.MaxRomSize;
					_fillStart = allocSize;

				} else if (allocSize < Assembler.MinRomSize) {
					ManifestWarningNoLine("Base ROM file is too small on its own. ROM will be padded to reach minimum length.");
					_fillStart = allocSize;
					allocSize = Assembler.MinRomSize;
					forceNullFill = true;
				}

			} else {
				_fillStart = (int) long.Min(baseRomData.Length, _romSize.Value);

				allocSize = _romSize.Value;
			}

			AllocateBaseRom(allocSize);
			Assembler.InitialRomSize = allocSize;
			Array.Copy(baseRomData, _baseRomData!, _fillStart);

		} else {
			_fillStart = 0;

			if (_romSize is null) {
				_baseRomData = null;
			} else {
				AllocateBaseRom(_romSize.Value);
				Assembler.InitialRomSize = _romSize.Value;
			}
		}

		if (!setSize) {
			ManifestWarningNoLine("With no 'romsize' or 'base' field, initial size has been set to minimum.");
			Assembler.InitialRomSize = Assembler.MinRomSize;
		}

		bool doNullFill = _baseRomData is not null && _fillStart < _baseRomData?.Length;

		if (TryGetArg("nullfill", out var nullfillGet)) {
			string nullfillOperand = nullfillGet.Value;
			int nullComma = nullfillOperand.IndexOf(',');

			string? nullFillType, nullFillValue = null;

			if (nullComma < 0) {
				nullFillType = nullfillOperand.Trim();
			} else {
				nullFillType = new(nullfillOperand.AsSpan(0, nullComma).Trim());

				if (++nullComma < nullfillOperand.Length) {
					var tmp = nullfillOperand.AsSpan(nullComma).Trim();

					if (!tmp.IsEmpty) {
						nullFillValue = new(tmp);
					}
				}
			}

			if (!forceNullFill && (_romSize is null || _baseRomData is null)) {
				ManifestWarning("Ignoring 'nullfill' while 'romsize' is unspecified.", nullfillGet.Line);
			} else {
				if (string.IsNullOrWhiteSpace(nullFillType)) {
					if (nullFillValue is not null) {
						ManifestWarning("No nullfill type provided.", nullfillGet.Line);
					}
				} else if (nullFillType.EqualsI("zero")) {
					if (nullFillValue is not null) {
						ManifestWarning("Ignoring 'nullfill' value while type is 'zero'.", nullfillGet.Line);
					}

					_baseRomData.AsSpan(_fillStart).Clear();
				} else if (nullFillType.EqualsI("byte")) {
					if (nullFillValue is null) {
						ManifestError("'nullfill=byte' requires a comma-separated argument.", nullfillGet.Line);
					} else {
						var fillspan = Helpers.CleanSplit(nullFillValue, ' ');

						int filllen = fillspan.Length;
						int linenum = nullfillGet.Line;
						byte[] fillarray = new byte[fillspan.Length];
						bool good = true;

						for (int fi = 0; fi < filllen; fi++) {
							string fillatom = fillspan[fi];
							if (Helpers.TryParseByte(fillatom, out byte fillb)) {
								fillarray[fi] = fillb;
							} else {
								ManifestError($"Invalid hex number in 'nullfill' value at index {fi}: {fillatom}", linenum);
								good = false;
							}
						}

						if (good && doNullFill) {
							Helpers.FillArray(fillarray, _baseRomData!, _fillStart);
						}
					}
				} else if (nullFillType.EqualsI("string")) {
					if (nullFillValue is null) {
						ManifestError("'nullfill=string' requires a comma-separated argument.", nullfillGet.Line);
					} else if (doNullFill) {
						Helpers.FillArray(System.Text.Encoding.ASCII.GetBytes(nullFillValue), _baseRomData!, _fillStart);
					}
				} else if (nullFillType.EqualsI("random")) {
					long rngseed1, rngseed2;

					if (nullFillValue is null) {
						rngseed1 = Random.Shared.NextInt64();
						rngseed2 = Random.Shared.NextInt64();
					} else {
						(rngseed1, rngseed2) = Helpers.HashString(nullFillValue);
					}

					if (doNullFill) {
						Helpers.FillRandom((ulong) rngseed1, (ulong) rngseed2, _baseRomData.AsSpan(_fillStart));
					}
				}
			}
		} else if (doNullFill) {
			_baseRomData?.AsSpan(_fillStart).Clear();
		}

		Assembler.SetBaseRom(_baseRomData);
	}

	internal void Configure() {
		try {
			if (ManifestGood && _assemblerNeedsUpdating) {
				PrepAssembler();
			}
		} catch {
			ManifestGood = false;
			throw;
		}
	}

	private void PrepAssembler() {
		if (!TryGetArg("entry", out var fileEntry)) {
			ManifestErrorNoLine("No entry file specified.");
			return;
		}

		if (!TryGetArg("mapmode", out var mapMode)) {
			ManifestErrorNoLine("No mapper mode specified.");
			return;
		}

		if (!TryGetString("output", out var outputGet)) {
			outputGet = Path.ChangeExtension(FileName, Igarashi.RomExtension);
		}

		string entryPoint = GetFileName(fileEntry.Value);

		if (RomHeader.TryGetMapperMode(mapMode.Value, out var modeEnum)) {
			if (Assembler is null
				|| Assembler.Mapper != modeEnum
				|| entryPoint != Assembler.EntryPoint) {

				Igarashi.Notice("Creating assembler...");
				Assembler = Assembler.CreateAssemblerWithMapper(modeEnum, entryPoint);
				Assembler.SourceChange += SomethingChanged;
			}
		} else {
			ManifestError($"Invalid mapper mode: {mapMode.Value}", mapMode.Line);
			return;
		}

		Igarashi.Notice("Configuring assembler...");

		Assembler.ClearInitialSymbols();
		Assembler.ClearInitialVariables();

		// needs relative path
		OutputPath = GetFileName(outputGet);

		if (OutputStream is null || OutputStream.Reload(OutputPath)) {
			OutputStream?.Dispose();

			OutputStream = new(outputGet, Helpers.WaitForAndCreateStream(outputGet));
		}

		if (TryGetArg("coprocessor", out var coprocessor)
			&& CoprocessorLookup.TryGetValue(coprocessor.Value, out var copval)) {
			Assembler.Coprocessor = copval;

		} else if (Assembler.Mapper is not MapperMode.Sa1) {
			Assembler.Coprocessor = Coprocessor.None;
		}

		bool autofill = GetBoolOrDefault("autofill", false, out var _);
		Assembler.AutoPopulateHeader = autofill;

		Assembler.Title = GetStringOrDefault("title");
		Assembler.MakerCode = GetStringOrDefault("makercode");
		Assembler.GameCode = GetStringOrDefault("gamecode");

		if (TryGetArg("region", out var regionGet)) {
			if (Region.TryGetRegion(regionGet.Value, out var regionObj)) {
				Assembler.Destination = regionObj;
			} else {
				ManifestWarning($"Invalid region name: '{regionGet.Value}'", regionGet.Line);
			}
		} else {
			Assembler.Destination = Region.Japan;
		}

		Assembler.RomVersion = GetByteOrDefault("version", 0);
		Assembler.SpecialVersion = GetByteOrDefault("specialversion", 0);
		Assembler.CartridgeSubtype = GetByteOrDefault("cartridgetype", 0);

		bool autochecksum = GetBoolOrDefault("checksum", false, out ArgParse parsed);

		if (parsed is ArgParse.Valid && (autofill && !autochecksum)) {
			ManifestWarningNoLine("Ignoring 'autochecksum=false' because header 'autofill=true'.");
			autochecksum = true;
		}
		Assembler.CalculateChecksum = autochecksum;

		Assembler.FastRom = GetBoolOrDefault("fastrom", false, out _);
		Assembler.ExtendedHeader = GetBoolOrDefault("extended", true, out _);

		if (TryGetArg("ramsize", out var ramsizeget)) {
			if (RomHeader.TryGetRamSize(ramsizeget.Value, out int ramsizeval)) {
				Assembler.RamSize = ramsizeval;
			} else {
				ManifestError($"Invalid argument to ramsize: \"{ramsizeget.Value}\"", ramsizeget.Line);
				Assembler.RamSize = 0;
			}
		} else {
			Assembler.RamSize = 0;
		}

		if (TryGetArg("romsize", out var romsizestr)) {
			if (RomHeader.TryGetRomSize(romsizestr.Value, out int romsizeget)) {
				_sizeChanged = _romSize != romsizeget;
				_romSize = romsizeget;
				_explicitSize = true;
			} else {
				ManifestError($"Invalid argument to romsize: \"{romsizestr.Value}\"", romsizestr.Line);
				_romSize = null;
				_explicitSize = false;
			}
		} else {
			_sizeChanged = _romSize is not null;
			_romSize = null;
			_explicitSize = false;
		}

		_assemblerIsSeeded = TryGetString("randomseed", out var randomseed);

		if (_assemblerIsSeeded) {
			var (seedA, seedB) = Helpers.HashString(randomseed);
			Assembler.SeedRNG(seedA, seedB);
		}

		if (TryGetArg("addsymbols", out var symrecord)) {
			var symbolNames = Helpers.CleanSplit(symrecord.Value, ',');

			foreach (string symbolId in symbolNames) {
				switch (symbolId.ToLower()) {
					case "standard":
						Assembler.AddSymbols(Igarashi.SPC);
						Assembler.AddSymbols(Igarashi.DSP);
						Assembler.AddSymbols(Igarashi.DMAalt);
						goto case "snes";

					case "snes":
					case "sfc":
						Assembler.AddSymbols(Igarashi.PPU);
						Assembler.AddSymbols(Igarashi.SCPU);
						Assembler.AddSymbols(Igarashi.Joypad);
						Assembler.AddSymbols(Igarashi.DMA);
						break;

					case "ppu":
						Assembler.AddSymbols(Igarashi.PPU);
						break;

					case "cpu":
						Assembler.AddSymbols(Igarashi.SCPU);
						break;

					case "joypad":
						Assembler.AddSymbols(Igarashi.Joypad);
						break;

					case "dma":
						Assembler.AddSymbols(Igarashi.DMA);
						break;

					case "sound":
					case "apu":
						Assembler.AddSymbols(Igarashi.SPC);
						Assembler.AddSymbols(Igarashi.DSP);
						break;

					case "spc":
						Assembler.AddSymbols(Igarashi.SPC);
						break;

					case "dsp":
						Assembler.AddSymbols(Igarashi.DSP);
						break;

					case "sa1":
					case "sa-1":
						Assembler.AddSymbols(Igarashi.SA1);
						break;

					case "sfx":
					case "gsu":
						Assembler.AddSymbols(Igarashi.SuperFX);
						break;

					default:
						ManifestWarning($"Ignoring invalid symbols group name {symbolId}", symrecord.Line);
						break;
				}
			}
		}

		Assembler.AddSymbols(_symbols.Values);
		Assembler.AddVariables(_variables.Values);

		Assembler.MaximumErrors = GetInt32OrDefault("maxerrors", int.MaxValue);
		Assembler.WarningsAreErrors = GetBoolOrDefault("warnaserror", false, out _);

		MissingTokenSeverity tokenWarnLevel = MissingTokenSeverity.Ambiguous;

		if (TryGetArg("tokens", out var tokensGet)) {
			if (!MissingTokenLookup.TryGetValue(tokensGet.Value, out tokenWarnLevel)) {
				ManifestError($"Invalid token warning level: '{tokensGet.Value}'", tokensGet.Line);
				tokenWarnLevel = MissingTokenSeverity.Ambiguous;
			}
		}

		Assembler.MissingTokenSeverity = tokenWarnLevel;

		RomOverflowAction overflowAction = RomOverflowAction.Error;

		if (TryGetArg("overflow", out var overflowGet)) {
			if (!OverflowLookup.TryGetValue(overflowGet.Value, out overflowAction)) {
				ManifestError($"Invalid overflow action level: '{overflowGet.Value}'", overflowGet.Line);
				overflowAction = RomOverflowAction.Error;
			}
		}
		Assembler.OverflowAction = overflowAction;

		if (TryGetTextStream("stdout", StdOut, out var stdoutGet)) {
			StdOut = stdoutGet;

		} else {
			StdOut = null;
		}

		if (TryGetTextStream("errorout", ErrOut, out var erroutGet)) {
			ErrOut = erroutGet;

		} else {
			ErrOut = null;
		}

		Incremental = Assembler.Incremental = GetBoolOrDefault("incremental", false, out _);

		_assemblerNeedsUpdating = false;
	}

	internal bool TryGetOutputStream([NotNullWhen(true)] out Stream? outStream) {
		outStream = OutputStream?.Item;

		return outStream is not null;
	}

	/// <returns>The parsed value or default.</returns>
	private bool GetBoolOrDefault(string argName, bool defaultValue, out ArgParse parseStatus) {
		if (TryGetArg(argName, out var argvalrecord)) {
			string argvalstr = argvalrecord.Value;
			if (argvalstr.EqualsI("true")) {
				parseStatus = ArgParse.Valid;
				return true;
			} else if (argvalstr.EqualsI("false")) {
				parseStatus = ArgParse.Valid;
				return false;
			} else {
				ManifestError($"Invalid value to {argName}: {argvalstr}. Expected 'true' or 'false'.", argvalrecord.Line);
				parseStatus = ArgParse.Invalid;
			}
		} else {
			parseStatus = ArgParse.Empty;
		}

		return defaultValue;
	}

	internal bool TryGetString(string key, [NotNullWhen(true)] out string? value) {
		if (_manifestArguments.TryGetValue(key, out var info)) {
			value = info.Value;
			return true;
		} else {
			value = null;
			return false;
		}
	}

	private string GetStringOrDefault(string key) {
		_ = TryGetString(key, out var ret);
		return ret ?? string.Empty;
	}

	internal bool TryGetTextStream(string key, ManifestTextStream? current, [NotNullWhen(true)] out ManifestTextStream? stream) {
		if (_manifestArguments.TryGetValue(key, out var info)) {
			string path = GetFileName(info.Value);
			FileRefreshResult result;
			if (current is not null) {
				if (path.SequenceEqual(current.FileName)) {
					result = current.Refresh();

					stream = current;

					if (result is FileRefreshResult.Bad) {
						ProblemLoadingFile(current.Error!, info.Line);
						return false;
					}

					return true;
				}
			}

			stream = ManifestTextStream.TryCreate(path, out result);

			if (result is FileRefreshResult.Bad) {
				ProblemLoadingFile(stream?.Error ?? "Couldn't get file.", info.Line);
				stream?.Dispose();

				stream = null;
				return false;
			}

			return true;

		} else {
			stream = null;
			return false;
		}
	}

	internal bool TryGetFileInfo(string key, [NotNullWhen(true)] out FileInfo? value, out int line) {
		if (_manifestArguments.TryGetValue(key, out var info)) {
			line = info.Line;
			value = new(GetFileName(info.Value));
			return true;
		} else {
			line = 0;
			value = null;
			return false;
		}
	}

	private bool TryGetArg(string key, [NotNullWhen(true)] out ArgInfo value) {
		return _manifestArguments.TryGetValue(key, out value);
	}

	public override FileRefreshResult Refresh() {
		if (!RevalidateHandle(out var newHandle)) {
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
					SafeFileHandle wrapper = new(Handle.DangerousGetHandle(), false);
					using FileStream fstream = new(wrapper, FileAccess.Read);
					using StreamReader reader = new(fstream);

					fstream.Position = 0;
					_manifestContents = reader.ReadToEnd();

					if (reader.EndOfStream) {
						Error = null;
						LastLoaded = lastLoad;
						return FileRefreshResult.Good;
					}

					ManifestErrorNoLine("Problem parsing manifest file.");
					return FileRefreshResult.Bad;

				} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
					Error = e.Message;
				}
			} else {
				Error = null;
				return FileRefreshResult.Unchanged;
			}
		}

		if (Error is not null) {
			ManifestErrorNoLine(Error);
		}

		_manifestContents = string.Empty;
		return FileRefreshResult.Bad;
	}

	internal void ParseManifest() {
		if (Refresh() is FileRefreshResult.Unchanged) {
			return;
		}

		foreach (var watcher in _watchedFiles.Values) {
			if (watcher.IsEmpty) {
				watcher.Enabled = false;
			} else {
				watcher.Clear();
			}
		}

		_myWatcher?.WatchFile(this);

		_assemblerNeedsUpdating = true;
		char[]? buffer = null;

		try {
			_manifestArguments.Clear();
			_variables.Clear();
			_symbols.Clear();

			var ManifestWordsSpan = ManifestOption.ManifestKeywords.GetAlternateLookup<ReadOnlySpan<char>>();

			Igarashi.Notice("Parsing manifest file...");

			ManifestGood = true;

			int lineNum = 0; // 0 to start at 1 because it increments at the beginning of the loop for simplicity

			Dictionary<string, ManifestOption>.AlternateLookup<ReadOnlySpan<char>>? cmdset = null;

			foreach (var lineElement in _manifestContents.EnumerateLines()) {
				var line = lineElement.TrimEnd();

				lineNum++;

				if (lineNum is 1) {
					if (line.Equals("[FUTABA:assemble]", StringComparison.OrdinalIgnoreCase)) {
						continue;
					}

					ManifestErrorNoLine("Manifest files must begin with '[FUTABA:assemble]'");
					return;
				}

				line = line.Trim();

				if (line.IsEmpty || line.StartsWith(';')) {
					continue;
				}

				int equalsAt = line.IndexOf('=');

				if (equalsAt >= 0) {
					ReadOnlySpan<char> cmdName = line[..equalsAt].Trim();

					if (cmdName.Length is 0) {
						ManifestError("Missing command name.", lineNum);
						continue;
					}

					var cmdVal = (equalsAt + 1) == line.Length ? [] : line[(equalsAt+1)..].Trim();

					char ftok = cmdName[0];

					if (ftok is '#') { // Symbol assignment
						string symName = new(cmdName[1..]);

						if (symName.IsWhiteSpace()) {
							ManifestError("Missing symbol name", lineNum);
							continue;
						}

						if (cmdVal.IsWhiteSpace()) {
							continue;
						}

						if (_symbols.ContainsKey(symName)) {
							ManifestWarning($"Duplicate declaration for symbol {symName}.", lineNum);
						}

						if (Helpers.TryParseValue(cmdVal, out decimal symval)) {
							if (AssignedSymbol.TryCreate(symName, symval, out var assym, out var symerr)) {
								_symbols.Add(symName, assym);
							} else {
								ManifestError(symerr, lineNum);
							}
						} else {
							ManifestError($"Invalid symbol assignment: {cmdVal}", lineNum);
						}

					} else if (ftok is '!') { // Variable assignment
						string varName = new(cmdName[1..]);

						if (varName.IsWhiteSpace()) {
							ManifestError("Missing symbol name", lineNum);
							continue;
						}

						if (_variables.ContainsKey(varName)) {
							ManifestWarning($"Duplicate declaration for variable !{varName}.", lineNum);
						}

						if (cmdVal.IsWhiteSpace()) {
							continue;
						}

						if (cmdVal is ['"', .. var contents, '"']) {
							if (Variable.TryCreate(varName, contents, out var addVar, out var varErr)) {
								_variables.Add(varName, addVar);
							} else {
								ManifestError(varErr, lineNum);
							}
						} else if (Helpers.TryParseValue(cmdVal, out decimal varVal)) {
							if (Variable.TryCreate(varName, varVal, out var addVar, out var varErr)) {
								_variables.Add(varName, addVar);
							} else {
								ManifestError(varErr, lineNum);
							}
						} else {
							ManifestError("Invalid variable assignment. Must use constant decimal, hex, or binary value, or string enclosed in quotes.", lineNum);
						}

						// Commands
					} else {
						if (cmdset is not Dictionary<string, ManifestOption>.AlternateLookup<ReadOnlySpan<char>> cmdset2) {
							ManifestError("Not in any category.", lineNum);
						} else {
							if (cmdset2.TryGetValue(cmdName, out var cmdReal)) {
								if (cmdVal.IsWhiteSpace()) {
									ManifestWarning($"Ignoring empty key", lineNum);

								} else {
									ref var addItem = ref CollectionsMarshal.GetValueRefOrAddDefault(_manifestArguments, cmdReal.Name, out bool existed);

									if (!existed) {
										addItem = new(lineNum, new string(cmdVal));
									} else {
										ManifestWarning($"Ignoring duplicate key: {cmdReal.Name}", lineNum);
									}
								}
							} else {
								ManifestError("Unrecognized command name.", lineNum);
							}
						}
					}
				} else {
					if (line[0] is '#' or '!') {
						ManifestError($"Missing assignment: '{line}'", lineNum);
					} else if (line[^1] is ':') {
						ReadOnlySpan<char> catName = line[..^1];

						if (ManifestWordsSpan.TryGetValue(catName, out var catter)) {
							cmdset = catter.GetAlternateLookup<ReadOnlySpan<char>>();
						} else {
							ManifestError($"Unrecognized category name: '{catName}'", lineNum);
						}

					} else {
						ManifestError($"Syntax error: '{line}'", lineNum);
					}
				}
			}
		} finally {
			if (buffer is not null) {
				ArrayPool<char>.Shared.Return(buffer);
			}
		}
	}

	void AllocateBaseRom(int size) {
		if (_baseRomData is null || (_baseRomData.Length != size)) {
			_baseRomData = GC.AllocateUninitializedArray<byte>(size);
		}
	}

	byte GetByteOrDefault(string key, byte defaultValue) {
		if (TryGetArg(key, out var argGet)) {
			if (Helpers.TryParseByte(argGet.Value, out byte value)) {
				return value;
			} else {
				ManifestWarning($"Unable to parse '{argGet.Value}' to an 8-bit value", argGet.Line);
			}
		}

		return defaultValue;
	}

	int GetInt32OrDefault(string key, int defaultValue) {
		if (TryGetArg(key, out var argGet)) {
			if (Helpers.TryParseInt32(argGet.Value, out int value)) {
				return value;
			} else {
				ManifestWarning($"Unable to parse '{argGet.Value}' to an integer value", argGet.Line);
			}
		}

		return defaultValue;
	}

	internal bool TryGetDiffFile([NotNullWhen(true)] out byte[]? binFile) {
		binFile = DiffRomFile?.Data;
		return binFile is not null;
	}

	void ProblemLoadingFile(Exception e, int line) {
		ProblemLoadingFile(e.Message, line);
	}

	void ProblemLoadingFile(string e, int line) {
		ManifestError($"Problem loading file: '{e}'", line);
	}

	void ManifestError(string err, int lineNumber) {
		Igarashi.Error($"Manifest error in {FileName}:{lineNumber}: {err}");
		ManifestGood = false;
	}

	void ManifestErrorNoLine(string err) {
		Igarashi.Error($"Manifest error in {FileName}: {err}");
		ManifestGood = false;
	}

	void ManifestWarning(string err, int lineNumber) {
		Igarashi.Warning($"Manifest warning in {FileName}:{lineNumber}: {err}");
	}

	void ManifestWarningNoLine(string err) {
		Igarashi.Warning($"Manifest warning in {FileName}: {err}");
	}

	public bool WaitForChange() {
		ObjectDisposedException.ThrowIf(_disposed, this);

		Helpers.DrainKeyBuffer();

		long lastChange = Stopwatch.GetTimestamp();

		bool anyChange = false;

		while (true) {
			_manifestWait.Wait(50);

			while (Console.KeyAvailable) {
				if (Console.ReadKey(true).Key is ConsoleKey.Escape) {
					return false;
				}
			}

			long waited = Stopwatch.GetTimestamp();

			if (_manifestWait.IsSet) {
				anyChange = true;
				_manifestWait.Reset();
				lastChange = Stopwatch.GetTimestamp();
			}

			if (anyChange && Stopwatch.GetElapsedTime(lastChange, waited).TotalMilliseconds >= 175) {
				return true;
			}
		}
	}

	static readonly Dictionary<string, MissingTokenSeverity> MissingTokenLookup = new(StringComparer.OrdinalIgnoreCase) {
		{ "off", MissingTokenSeverity.Ignore },
		{ "ignore", MissingTokenSeverity.Ignore },
		{ "ambiguous", MissingTokenSeverity.Ambiguous },
		{ "aggressive", MissingTokenSeverity.AbsolutePointers },
		{ "absolute", MissingTokenSeverity.AbsolutePointers },
		{ "all", MissingTokenSeverity.AllInstructions },
	};

	static readonly Dictionary<string, RomOverflowAction> OverflowLookup = new(StringComparer.OrdinalIgnoreCase) {
		{ "error", RomOverflowAction.Error },
		{ "grow", RomOverflowAction.Grow },
		{ "expand", RomOverflowAction.Expand },
	};

	static readonly Dictionary<string, Coprocessor> CoprocessorLookup = new(StringComparer.OrdinalIgnoreCase) {
		{ "none", Coprocessor.None },
		{ "sa1", Coprocessor.SA1 },
		{ "sa-1", Coprocessor.SA1 },
		{ "gsu", Coprocessor.GSU },
		{ "sfx", Coprocessor.SuperFX },
		{ "superfx", Coprocessor.SuperFX },
		{ "dsp", Coprocessor.DSP },
		{ "dsp1", Coprocessor.DSP },
		{ "obc1", Coprocessor.OBC1 },
		{ "sdd1", Coprocessor.SDD1 },
		{ "srtc", Coprocessor.SRTC },
		{ "custom", Coprocessor.Custom },
		{ "other", Coprocessor.Other },
	};

	private record LoadedItem<T> : IDisposable {
		public string Name { get; }
		public DateTime Loaded { get; }
		public T Item { get; private set; }
		private bool _disposed = false;

		public LoadedItem(string name, T item) {
			name = Path.GetFullPath(name);
			Name = name;
			Loaded = File.GetLastWriteTimeUtc(name);
			Item = item;
		}

		public bool Reload(FileInfo file) {
			return file.FullName != Name || file.LastWriteTimeUtc != Loaded;
		}

		public bool Reload(string file) {
			file = Path.GetFullPath(file);
			return file != Name || File.GetLastWriteTimeUtc(file) != Loaded;
		}

		~LoadedItem() {
			Dispose(false);
		}

		public void Dispose() {
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		private void Dispose(bool disposing) {
			if (_disposed) {
				return;
			}

			_disposed = true;

			if (disposing && Item is IDisposable d) {
				d.Dispose();
			}

			Item = default!;
		}
	}

	public void TryExportSymbols() {
		if (Assembler is not null) {
			if (TryGetArg("symbols", out var symbolsOutput)) {
				var symtoks = Helpers.CleanSplit(symbolsOutput.Value, ',');

				foreach (var symtype in symtoks) {
					if (SymbolsOutputLookup.TryGetValue(symtype, out var func)) {
						func(OutputPath, Assembler);
					} else {
						ManifestWarning($"Unrecognized symbol output type: '{symtype}", symbolsOutput.Line);
					}
				}
			}
		}
	}

	protected override void Subdispose(bool disposing) {
		if (disposing) {
			foreach(var v in _watchedFiles.Values) {
				v?.Dispose();
			}

			foreach(var v in _loadedBinaries.Values) {
				v?.Dispose();
			}

			_manifestWait.Dispose();

			// No explicit disposal necessary, because the property setter handles that.
			StdOut = null;
			ErrOut = null;
			Assembler = null;
			OutputStream = null;
			DiffRomFile = null;
			BaseRomFile = null;
		}

		_baseRomData = null;
		_manifestContents = string.Empty;

		_watchedFiles.Clear();
		_loadedBinaries.Clear();
	}

	static readonly Dictionary<string, Action<string, Assembler>> SymbolsOutputLookup = new(StringComparer.OrdinalIgnoreCase) {
		{ "mesen", Igarashi.ExportSymbols_Mlb },
		{ "mlb", Igarashi.ExportSymbols_Mlb },
		{ "wla", Igarashi.ExportSymbols_Wla },
	};

	private readonly record struct ArgInfo(int Line, string Value);

	private enum ArgParse {
		Empty = 0,
		Valid,
		Invalid,
	}

	internal string GetFileName(string path) {
		if (Path.IsPathFullyQualified(path)) {
			return path;

		} else if (DirectoryName is not null) {
			return Path.GetFullPath(Path.Join(DirectoryName, path));

		} else {
			throw new InvalidOperationException("Unable to find current directory.");
		}
	}

	[return: NotNullIfNotNull(nameof(directoryName))]
	private ManifestWatcher? GetWatcher(string? directoryName) {
		if (directoryName is null) {
			return null;
		}

		ref var watcher = ref CollectionsMarshal.GetValueRefOrAddDefault(_watchedFiles, directoryName, out _);

		if (watcher is null) {
			watcher = new(directoryName);
			watcher.SourceChange += SomethingChanged;
		} else {
			watcher.Enabled = true;
		}

		return watcher;
	}

	private bool TryGetBinaryFile(string key, [NotNullWhen(true)] out ManifestBinary? file, out FileRefreshResult result) {
		if (!TryGetArg(key, out var argGet)) {
			file = null;
			result = FileRefreshResult.Bad;
			return false;
		}

		string path = argGet.Value;

		try {
			var fullPath = GetFileName(path);

			if (fullPath is not null) {
				ref ManifestBinary? fileRef = ref CollectionsMarshal.GetValueRefOrAddDefault(_loadedBinaries, fullPath!, out _);

				if (fileRef is not null) {
					result = fileRef.Refresh();

				} else {
					fileRef = ManifestBinary.TryCreate(fullPath, out result);
				}

				if (fileRef.Error is not null) {
					ManifestError($"Problem loading file: {fileRef.Error}", argGet.Line);

					// we still want to watch this path for changes
					GetWatcher(Path.GetDirectoryName(fullPath))?.WatchFile(fullPath);

					file = null;
					return false;
				}

				GetWatcher(fileRef.DirectoryName)?.WatchFile(fileRef);

				file = fileRef;
				return true;

			} else {
				file = null;
				result = FileRefreshResult.Bad;
				return false;
			}
		} catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
			ManifestError($"Problem loading file: '{path}' - {e.Message}", argGet.Line);
			file = null;
			result = FileRefreshResult.Bad;
			return false;
		}
	}
}
