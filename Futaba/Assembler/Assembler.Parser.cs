namespace Futaba;

unsafe partial class Assembler {
	private const int MaxChain = 512;

	/// <summary>
	/// Returns whether or not this instance is busy with assembly.
	/// </summary>
	public bool Busy => _busy;
	private bool _busy = false;

	private SourceLink? _previousState = null;
	private SourceObject _currentSourceObject = SourceFile.Empty;
	private SourceLine CurrentSourceLine => new(_currentSourceObject, _sourceLine, _commandStart);

	private char* _reading = default;
	private char* _fileEnd = default;
	private char* _commandStart = default;
	private ScopeLink? _scopeChain = null;
	private int _sourceLine = 0;
	private ContextMode _context = ContextMode.Code;

	private void TryAssembly() {
		try {
			// refresh file watchers

			// TODO consider tracking how many consecutive runs a watcher is unused for then disposing of it
			// TODO instead of clearing, have it specifically remove/tag unused files (maybe move to later for that)
#warning kinda need this to avoid race conditions where the file changes during this precise period, but not yet
			foreach (FileWatcher watcher in _watchedFiles.Values) {
				watcher.Revalidate();
			}

			MessageOut.Reset();
			ErrorOut.Reset();

			//
			// reset the assembler's state
			//

			ErrorCount = 0;
			WarningCount = 0;
			ErrorLine = null;

			if (!TryGetSource(EntryPoint, out var entry)) {
				return;
			}

			_shutUpAboutAddresses = false;
			_shutUpAboutSegments = false;

			_random.Reseed(_randomSeed);

			_offset = 0;
			_site = 0;
			_pc = OffsetToAddress(0);

			// this takes care of _time and pointers
			ResetRomBuffer();

			// Initial pass of header sets properties that the user can overwrite
			if (AutoPopulateHeader) {
				InitializeHeader();
			}

			_architecture = SnesArchitecture.WDC65816;
			_bpControl = BreakpointsControl.Off;

			_bankGuardMask = BankGuardMask_Half;
			_inProvenance = false;
			_nextAllocBlockStart = -1;

			//
			// reset symbols and variables
			//

			_symbols.Clear();
			_symbols.CopyEntries(_initialSymbols);

			Array.Clear(_pluslabels);
			Array.Clear(_minuslabels);

			_variables.Clear();

			foreach ((string name, Variable variable) in _initialVariables) {
				_variables.Add(name, variable.Clone());
			}

			_copVectorNative = null;
			_brkVector = null;
			_abortVectorNative = null;
			_nmiVectorNative = null;
			_irqVectorNative = null;
			_copVectorEmulation = null;
			_abortVectorEmulation = null;
			_nmiVectorEmulation = null;
			_resetVector = null;
			_irqVectorEmulation = null;

			RequiredInitAndCleanUp();

			//
			// reset source state
			//

			_context = ContextMode.Code;
			TransferSourceControl(entry);
			_previousState = null; // This must occur after TransferSourceControl!

			//
			// assembly
			//

			StartAssembly();

			ResolveAllRequests();

			AdjustInterruptVectors();

			if (AutoPopulateHeader) {
				FinalizeHeader();
			} else if (CalculateChecksum) {
				RecalculateChecksum();
			}

		} catch {
			if (_currentSourceObject == SourceFile.Empty) {
				ErrorLine = "Unable to determine line.";
			} else {
				ErrorLine = $"{CurrentSourceLine}";
			}

			throw;

		} finally {
			RequiredInitAndCleanUp();

			_currentSourceObject = SourceFile.Empty;

			//
			// Tag all files as not being used
			// Dispose of and remove entries that didn't get reused.
			//

			ClearWatchedFiles(_loadedFiles);
			ClearWatchedFiles(_loadedBinaries);

			_unusedFiles.Clear();

			//
			// misc.
			//

			foreach (var srcObj in _loadedSourceObjects) {
				srcObj?.Dispose();
			}

			_loadedSourceObjects.Clear();
			_macros.Clear();
			_functions.Clear();
			_encoders.Clear();

			_simpleRequests.Clear();
			_fillRequests.Clear();
			_jumpRequests.Clear();
			_branchRequests.Clear();

			_segments.Clear();

			_pcStack.Clear();
			_provStack.Clear();
		}
	}

	private void StartAssembly() {
		do {
			while (_reading < _fileEnd) {
				// find the next command
				char nextChar = *_reading;

				// these are so common that we'll handle them outside of the switch for efficiency
				// skip over spaces
				if (nextChar.IsSkippableSpace) {
					// very fast whitespace skipping
					char* readSkip = _reading; // put in register
					while ((++readSkip)->IsSkippableSpace) ;
					_reading = readSkip;
					continue;

				} else if (nextChar is NewLine) {
					_reading++;
					_sourceLine++;
					continue;
				}

				_commandStart = _reading;

				// everything else is some sort of interesting character!
				switch (nextChar) {
					// skip over comments
					case AsmSyntax.Comment:
						FastRead.ReadUntilLineEnd(ref _reading, _fileEnd);
						continue;

					case AsmSyntax.CommandSeparator:
						if (FastRead.ColonIsSeparator(_reading)) {
							_reading += 2;
						} else {
							UnexpectedCharacter();
							AbortCommand();
						}
						continue;

					case '|':
						GenerateAddressMarker();
						continue;

					case AsmSyntax.VarToken:
						DeclareVariable();
						continue;

					case '#':
						GenerateExtrinsicLabel();
						continue;

					case '%':
						InvokeMacro();
						continue;

					case '+':
					case '-':
						GenerateRelativeLabel(nextChar);
						continue;

					case '^':
						GenerateBuoy();
						continue;

					case AsmSyntax.SublabelDelimiter:
						GenerateSublabel();
						continue;

					case '`':
						GenerateBreakpoint();
						continue;

					case '0' or '1' or '2' or '3' or '4' or '5' or '6' or '7' or '8' or '9':
					case '/':
					case '"':
					case '$':
					case '&':
					case '\'':
					case '(':
					case ')':
					case '*':
					case ',':
					case '<':
					case '=':
					case '>':
					case '\\':
					case '[':
					case ']':
					case '~':
					case '@':
						UnexpectedCharacter();
						AbortCommand();
						continue;

					// undocumented because I honestly hate this
					case '{':
					case '}':
						_reading++;
						continue;

					// symbols / labels / mnemonics / directives
					case 'A' or 'B' or 'C' or 'D' or 'E' or 'F' or 'G' or 'H' or 'I' or 'J' or 'K' or 'L' or 'M' or
							'N' or 'O' or 'P' or 'Q' or 'R' or 'S' or 'T' or 'U' or 'V' or 'W' or 'X' or 'Y' or 'Z' or
							'a' or 'b' or 'c' or 'd' or 'e' or 'f' or 'g' or 'h' or 'i' or 'j' or 'k' or 'l' or 'm' or
							'n' or 'o' or 'p' or 'q' or 'r' or 's' or 't' or 'u' or 'v' or 'w' or 'x' or 'y' or 'z' or '_':
						// no need to do an identifier check, since the first character is absolutely valid
						OperandString nextName = FastRead.ReadAlphaNumeric(ref _reading, _fileEnd);

						// check for a colon
						if (*_reading is ':') {
							_reading++;

							if (DemandSpaceAfterColon()) {
								Label addLabel = new(new(nextName), Provenance, _pc, _offset);

								AddOrReplaceSymbol(addLabel);
								UpdateHierarchy(addLabel.Name, 0);

								if (_pooling) {
									Error($"Use '{Directives.ENDPOOL}' before declaring a new hierarchy.");
									ClearPools();
								}
							}

							continue;
						}

						char* peeking = _reading;

						FastRead.SkipInlineWhitespace(ref peeking, _fileEnd);

						if (*peeking is '=') {
							_reading = peeking + 1;
							CreateAssignedSymbol(nextName);
							continue;
						}

						// try treating it as a data statement
						if (nextName.Length is 2 && nextChar is 'd' or 'D') {
							// we could technically do a special check for the SPC instruction di here
							// but no one should ever use that, so who cares if it's a little slower?
							switch (nextName[1]) {
								case 'b' or 'B': DoDataItems(1); continue;
								case 'w' or 'W': DoDataItems(2); continue;
								case 'l' or 'L': DoDataItems(3); continue;
								case 'd' or 'D': DoDataItems(4); continue;
							}
						}

						// test for it being an instruction
						// if it is, assemble it
						if (_architecture is SnesArchitecture.WDC65816) {
							OpWdc opType = TestFor65816(nextName);

							if (opType is not OpWdc.NotGood) {
								Assemble65816(opType);
								continue;
							}
						} else if (_architecture is SnesArchitecture.SPC700) {
							OpSPC opType = TestForSPC700(nextName);

							if (opType is not OpSPC.NotGood) {
								AssembleSPC700(opType);
								continue;
							}
						} else if (_architecture is SnesArchitecture.SuperFX) {
							OpSFX opType = TestForSuperFX(nextName);

							if (opType is not OpSFX.NotGood) {
								AssembleSuperFX(opType);
								continue;
							}
						}

						HandleDirectives(nextName);
						continue;

					default:
						UnexpectedCharacter();
						AbortCommand();
						continue;

				} // end switch
			} // end source while
		} while (PopSourceControl()); // end stack while
	}

	private void HandleDirectives(OperandString directive) {
		// Assume everything else is a directive
		int directiveLength = directive.Length;

		if (directiveLength <= Directives.LongestDirectiveLength) {
			scoped Span<char> directiveLower = stackalloc char[directiveLength];
			directive.FastLower(directiveLower);

			switch (directiveLower) {
				case Directives.PILING:
					Directive_PILING();
					return;

				case Directives.DOCK:
					Directive_DOCK();
					return;

				case Directives.UNDOCK:
					_currentSegment = null;
					FinishCommand();
					return;

				case Directives.POOL:
					Directive_POOL();
					return;

				case Directives.ENDPOOL:
					if (!_pooling) {
						Warning("Not currently pooling.");
					}

					ClearPools();
					FinishCommand();
					return;

				case Directives.INCSRC:
					Directive_INCSRC();
					return;

				case Directives.INCBIN:
					Directive_INCBIN();
					return;

				case Directives.ORG:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.ORG, SymbolContext.RomAddress, out IExpressionReturn orgpc)) {
						TryMovePC(orgpc);
					}
					return;

				case Directives.SITE:
					if (DemandSpaceWithError()
						&& DemandRestOfCommand(out OperandString site)) {
						if (site.OnlyCharIs(SPLAT)) {
							_inProvenance = false;
						} else {
							IExpressionReturn siteval = ParseOperand(site, SymbolContext.Provenance);

							if (siteval.Resolved) {
								Provenance = siteval.ValueInt32;
							} else {
								Error_BadResolve(siteval, MsgInfo.MustBeResolvedNow(Directives.SITE));
							}
						}
					}
					return;

				case Directives.SAFEORG:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.SAFEORG, SymbolContext.RomAddress, out IExpressionReturn safeorg)) {
						WarnCounter(safeorg.ValueInt32, _pc);
						TryMovePC(safeorg);
					}
					return;

				case Directives.WARNPC:
				case Directives.GUARDPC:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.GUARDPC, SymbolContext.RomAddress, out IExpressionReturn warnpc)) {
						WarnCounter(warnpc.ValueInt32, _pc);
					}
					return;

				case Directives.WARNSITE:
				case Directives.GUARDSITE:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.GUARDSITE, SymbolContext.Provenance, out IExpressionReturn warnsite)) {
						WarnCounter(warnsite.ValueInt32, Provenance);
					}
					return;

				case Directives.SKIP:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.SKIP, SymbolContext.Default, out IExpressionReturn skipSize)) {
						Skip(skipSize.ValueInt32);
					}
					return;

				case Directives.SKIPTO:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.SKIPTO, SymbolContext.Provenance, out IExpressionReturn skiptoExpr)) {
						int skiptoValue = skiptoExpr.ValueInt32;

						if (skiptoValue > 0) {
							int skipAmount = skiptoValue - Provenance;

							if (skipAmount >= 0) {
								Skip(skipAmount);
							} else {
								Error($"Target of {Directives.SKIPTO} is behind current provenance.");
							}
						} else {
							Error(MsgInfo.PositiveArgument);
						}
					}
					return;

				case Directives.ALIGN:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.ALIGN, SymbolContext.RomAddress, out IExpressionReturn alignSize)) {
						int alignValue = alignSize.ValueInt32;

						if (alignValue > 0) {
							int skipAmount = _pc % alignValue;

							if (skipAmount is not 0) {
								Skip(alignValue - skipAmount);
							}
						} else {
							Error(MsgInfo.PositiveArgument);
						}
					}
					return;

				case Directives.ARRANGE:
					if (DemandSpaceWithError()
						&& TryReadRestAsExpression(Directives.ARRANGE, SymbolContext.Provenance, out IExpressionReturn arrangeSize)) {
						int arrangeValue = arrangeSize.ValueInt32;

						if (arrangeValue > 0) {
							int skipAmount = Provenance % arrangeValue;

							if (skipAmount is not 0) {
								Skip(arrangeValue - skipAmount);
							}
						} else {
							Error(MsgInfo.PositiveArgument);
						}
					}
					return;

				case Directives.PUSHPC:
					PushPC();
					FinishCommand();
					return;

				case Directives.PULLPC:
					PullPC();
					FinishCommand();
					return;

				case Directives.PUSHSITE:
					PushProvenance();
					FinishCommand();
					return;

				case Directives.PULLSITE:
					PullProvenance();
					FinishCommand();
					return;

				case Directives.BANKGUARD:
					Directive_BANKGUARD();
					return;

				case Directives.REBANK:
					Directive_REBANK();
					return;

				case Directives.ALLOCATE:
					ContextMode prev = _context;
					_context = ContextMode.Allocation;
					Directive_ALLOCATE();
					_context = prev;
					return;

				case Directives.FILL:
					Directive_FILL();
					return;

				case Directives.BREAKPOINTS:
					Directive_BREAKPOINTS();
					return;

				case Directives.LANG:
				case Directives.ARCH:
					Directive_LANG();
					return;

				case Directives.VECTOR:
					Directive_VECTOR();
					return;

				case Directives.MMC:
					Directive_MMC();
					return;

				case Directives.RAW:
					Directive_RAW();
					return;

				case Directives.BYTE:
				case Directives.WORD:
				case Directives.LONG:
				case Directives.DOUBLE:
				case Directives.SIZE:
				case Directives.COUNT:
				case Directives.RANDOM:
				case Directives.ENDALLOCATE:
					Error(MsgInfo.UnexKeyword, directive.ToString());
					AbortCommand();
					return;

				default:
					if (HandleMoreDirectives(directiveLower)) {
						return; // exit if directive was handled
					}
					break; // otherwise fall through to the error
			}
		}

		Error("Unrecognized text", $"\"{CharSpanHelpers.ClampForMessage(directive)}\"");
		AbortCommand();
	}

	// These directives can be used in multiple block types,
	// so they're split out for shared access.
	private bool HandleMoreDirectives(CharSpan directive) {
		switch (directive) {
			case Directives.PRINT:
				if (TryGetPrintContents(out var contents)) {
					if (contents is not null) {
						MessageOut.WriteLine(contents);
					} else {
						MessageOut.WriteLine();
					}
				}
				return true;

			case Directives.PRINTF:
				Directive_PRINTF();
				return true;

			case Directives.WARN:
				if (TryGetPrintContents(out contents)) {
					if (_errorsToConsole) {
						Console.ForegroundColor = WarningColor;
					}

					ErrorOut.Write(CurrentSourceLine);
					ErrorOut.Write(WarningText);
					ErrorOut.Write(contents ?? "Unspecified warning");

					if (_errorsToConsole) {
						Console.ResetColor();
					}

					ErrorOut.WriteLine();

					IncrementWarnings();
				}
				return true;

			case Directives.ERROR:
				if (TryGetPrintContents(out contents)) {
					if (_errorsToConsole) {
						Console.ForegroundColor = ErrorColor;
					}

					ErrorOut.Write(CurrentSourceLine);
					ErrorOut.Write(ErrorText);
					ErrorOut.Write(contents ?? "Unspecified error");

					if (_errorsToConsole) {
						Console.ResetColor();
					}

					ErrorOut.WriteLine();

					IncrementErrors();
				}
				return true;

			case Directives.MACRO:
				Directive_MACRO();
				return true;

			case Directives.FUNCTION:
				Directive_FUNCTION();
				return true;

			case Directives.REPEAT:
				Directive_REPEAT();
				return true;

			case Directives.ENDREPEAT:
				Directive_ENDREPEAT();
				return true;

			case Directives.IF:
				Directive_IF();
				return true;

			case Directives.ELSE:
				Directive_ELSE();
				return true;

			case Directives.ENDIF:
				Directive_ENDIF();
				return true;

			case Directives.ENCODER:
				Directive_ENCODER();
				return true;

			case Directives.PILE:
				Directive_PILE();
				return true;

			case Directives.PLOP:
				Directive_PLOP();
				return true;
		}

		return false;
	}

	/// <summary>
	/// Things that should be done both before and after assembly
	/// to clean up allocations and maintain a consistent state.
	/// </summary>
	private protected virtual void RequiredInitAndCleanUp() {
		_currentEncoder = SnesEncoder.ASCII;

		_previousState = null;
		_scopeChain = null;
		_currentSegment = null;

		Array.Fill(_nameHierarchy, string.Empty);
		Array.Clear(_pcHierarchy);

		ClearPools();
	}

	private void TransferSourceControl(SourceObject source) {
		if (source.SourceType > SourceObjectType.UnwatchedTypes) {
			_loadedSourceObjects.Add(source);
		}

		if ((_previousState?.Depth ?? 0) >= MaxChain) {
			string errorText = $"The maximum number ({MaxChain}) of nested or chained assembly objects has been hit.";

			// need to call this specific method,
			// because we don't want to increment errors only to have it throw a max errors exception
			ErrorOutWrite(ErrorText, errorText, null, CurrentSourceLine, ErrorColor);

			throw new AssemblyAbortedException(errorText, AbortReason.RecursionLimit);
		}

		_previousState = new(_currentSourceObject, _reading, _sourceLine, _scopeChain, _previousState);

		_currentSourceObject = source;
		_fileEnd = source.SourceEnd;
		_reading = source.SourceStart;
		_commandStart = _reading;
		_sourceLine = 1;
		_scopeChain = null;
	}

	private bool PopSourceControl() {
		// errors for unclosed blocks
		while (_scopeChain is not null) {
			string errorMessage = _scopeChain switch {
				RepeatLink /*     */ => MsgInfo.UnclosedRepeat,
				IfLink /*         */ => MsgInfo.UnclosedIf,
				_ /*              */ => "Unclosed syntax block"
			};

			Error(errorMessage);

			_scopeChain = _scopeChain.Parent;
		}

		// check the parent for where to resume or if we should end
		if (_previousState is SourceLink nextSource) {
			_previousState = nextSource.Parent;
			(_currentSourceObject, _reading, _sourceLine, _scopeChain) = nextSource;
			_fileEnd = _currentSourceObject.SourceEnd;
			return true;

		} else {
			return false;
		}
	}

	private enum ContextMode {
		Code,
		Allocation
	}

	private abstract class ScopeLink(ScopeLink? parent) {
		internal ScopeLink? Parent { get; } = parent;
		internal int Depth { get; } = parent?.Depth + 1 ?? 1;
	}

	private sealed class IfLink(ScopeLink? parent) : ScopeLink(parent) {
		internal bool HitElse { get; set; } = false;
	}

	private sealed class RepeatLink(char* start, int loops, int firstLine, ScopeLink? parent) : ScopeLink(parent) {
		private int _loopz = loops;
		public char* Start => start;
		public int FirstLine => firstLine;
		public bool TickLoops() {
			return (--_loopz) > 0;
		}
	}

	private sealed class SourceLink(SourceObject source, char* current, int line, ScopeLink? scopeStack, SourceLink? parent) {
		internal SourceLink? Parent { get; } = parent;
		internal SourceObject Source { get; } = source;
		internal char* Current { get; } = current;
		internal int Line { get; } = line;
		internal ScopeLink? ScopeChain { get; } = scopeStack;
		internal int Depth { get; } = (parent?.Depth + 1) ?? 0;

		public void Deconstruct(out SourceObject _source, out char* _current, out int _line, out ScopeLink? _scopeChain) {
			_current = Current;
			_line = Line;
			_source = Source;
			_scopeChain = ScopeChain;
		}
	}
}
