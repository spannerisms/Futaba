namespace Futaba;

unsafe partial class Assembler {
	private void FinishCommand() {
		if (!AdvanceOverWhitespace()) {
			Error(MsgInfo.CommandGarbage);
			AbortCommand();
		}
	}

	/// <summary>
	/// returns true if hit end of command
	/// </summary>
	private bool AdvanceOverWhitespace() {
		FastRead.SkipInlineWhitespace(ref _reading, _fileEnd);

		if (*_reading is AsmSyntax.Comment) {
			FastRead.ReadUntilLineEnd(ref _reading, _fileEnd);
			return true;
		}

		return AtEndOfCommand();
	}

	private bool AtEndOfCommand() {
		char* rd = _reading;

		if (rd >= _fileEnd) {
			return true;
		}

		return (*rd is NewLine or AsmSyntax.Comment) || FastRead.TestIfColonAndSeparator(rd);
	}

	/// <summary>
	/// Returns false and aborts if no space
	/// </summary>
	private protected bool DemandSpaceWithError() {
		if (_reading->IsSkippableSpace) {
			FastRead.SkipInlineWhitespace(ref _reading, _fileEnd);
			return true;

		} else {
			if (AtEndOfCommand()) {
				Error("Unexpected end of command");
			} else {
				UnexpectedCharacter();
				AbortCommand();
			}
			return false;
		}
	}

	private protected void AbortCommand() {
		char* read = _reading;
		char* theend = _fileEnd;

		while (read < theend) {
			char c = *read;

			if (c is NewLine or AsmSyntax.Comment) {
				break;
			}

			if (FastRead.TestIfColonAndSeparator(read)) {
				break;
			}

			// no need to validate these, because the command has been aborted
			if (c is CharDelim) {
				_ = FastRead.SkipToMatchingApos(ref read, theend);
			}

			if (c is StringDelim) {
				_ = FastRead.SkipToMatchingQuote(ref read, theend);
			}

			read++;
		}

		_reading = read;
	}

	private bool DemandRomAddress(int address) {
		if (!AddressIsRom(address)) {
			Error(MsgInfo.NotRomAddress);
			AbortCommand();
			return false;
		}

		return true;
	}


	private bool TestIsQuotedStringAndExplode(CharSpan arg, [NotNullWhen(true)] out string? exploded) {
		if (arg is [StringDelim, .. CharSpan contents, StringDelim]) {
			exploded = ExplodeStringContents(contents);
			return true;
		} else {
			exploded = null;
			return false;
		}
	}

	private bool TryGetQuotedStringExploded(CharSpan arg, [NotNullWhen(true)] out string? exploded) {
		if (arg is [StringDelim, .. CharSpan contents, StringDelim]) {
			exploded = ExplodeStringContents(contents);
			return true;
		} else {
			exploded = null;
			Error("Invalid string");
			return false;
		}
	}

	private SizeToken GetSizeToken() {
		char* read = _reading;

		if (*read is '.') {
			read += 2;

			if (read->IsSkippableSpace) {
				read++;
				_reading = read;
				char tok = (read - 2)->FastLower();

				switch (tok) {
					case 'b': return SizeToken.B;
					case 'w': return SizeToken.W;
					case 'l': return SizeToken.L;
				}

				Error(MsgInfo.InvalidAddressingMode, details: $"invalid size token: {tok}.");

			} else {
				_reading = read;
				UnexpectedCharacter();
			}

		} else if (read->IsNiceBoundary) {
			return SizeToken.Unspecified;

		} else {
			UnexpectedCharacter();
		}

		return SizeToken.Invalid;
	}

	private bool ReadUntilAllocator(out OperandString preContents) {
		char* theend = _fileEnd;
		char* read = _reading;

		for (; read < theend; read++) {
			char c = *read;

			if (c is NewLine or AsmSyntax.Comment) {
				break;
			}

			if (c is StringDelim) {
				_ = FastRead.SkipToMatchingQuote(ref read, theend);

			} else if (c is CharDelim) {
				_ = FastRead.SkipToMatchingApos(ref read, theend);

			} else if (c is AsmSyntax.CommandSeparator) {
				if (FastRead.ColonIsSeparator(read)) {
					preContents = new(_reading, read);
					_reading = read + 1;
					return false;
				}

				if (read[1] is ':') {
					preContents = new(_reading, read);
					_reading = read + 2;
					return true;
				}
			}
		}

		preContents = OperandString.CreateTrimmed(_reading, read);
		_reading = read;
		return false;
	}

	private bool ReadForAllocator(out OperandString postContents) {
		if (!AdvanceOverWhitespace()) {
			if (FastRead.IsAllocator(_reading)) {
				_reading += 2;
				ReadRestOfCommand(out postContents);
				return true;
			}
		}

		postContents = default;
		return false;
	}

	private bool TryReadRestAsExpression(string directiveName, SymbolContext context, out IExpressionReturn value) {
		if (DemandRestOfCommand(out OperandString skipArg)) {
			value = ParseOperand(skipArg, context);

			if (value.Resolved) {
				return true;

			} else {
				Error_BadResolve(value, MsgInfo.MustBeResolvedNow(directiveName));
			}
		}

		value = MathHelpers.InvalidExpression;
		return false;
	}

	private CharSpan GetNextKeyword() {
		FastRead.SkipInlineWhitespace(ref _reading, _fileEnd);

		var cspan = FastRead.ReadAlphaNumericSpan(ref _reading, _fileEnd);

		int len = cspan.Length;

		if (len is < 1) {
			return string.Empty;

		} else if (len > Directives.LongestDirectiveLength) {
			// if it's too long, it will definitely fail
			// so just return without transforming
			return cspan;
		}

		Span<char> dspan = stackalloc char[len];
		cspan.FastLower(dspan);
		return new string(dspan);
	}

	/// <inheritdoc cref="RestOfCommand(out char*, out char*)"/>
	private protected bool ReadRestOfCommand(out CharSpan operand) {
		if (RestOfCommand(out char* opstart, out char* opend)) {
			operand = CharSpanHelpers.CreateSpan(opstart, opend);
			return true;
		}

		operand = [];
		return false;
	}

	/// <inheritdoc cref="RestOfCommand(out char*, out char*)"/>
	private protected bool ReadRestOfCommand(out OperandString operand) {
		if (RestOfCommand(out char* opstart, out char* opend)) {
			operand = new(opstart, opend);
			return true;
		}

		operand = default;
		return false;
	}

	private bool DemandRestOfCommand(out OperandString operand) {
		if (ReadRestOfCommand(out operand)) {
			return true;

		} else {
			Error(MsgInfo.MissingDirectiveArgument);
			return false;
		}
	}

	private bool CaptureLine(out CharSpan operand) {
		bool ret = ReadRestOfCommand(out operand);

		if (*_reading is NewLine) {
			_sourceLine++;
			_reading++;
		}

		return ret;
	}

	/// <summary>
	/// doesn't advance on new lines
	/// </summary>
	private bool CaptureLineShort(out CharSpan operand) {
		bool ret = ReadRestOfCommand(out operand);

		if (!ret) {
			CaptureLineContinue();
		}

		return ret;
	}

	/// <summary>
	/// Advances for new line if necessary
	/// </summary>
	private void CaptureLineContinue() {
		if (*_reading is NewLine) {
			_sourceLine++;
			_reading++;
		}
	}


	/// <summary>
	/// returns false if nothing is found. trims ends of string
	/// </summary>
	private bool RestOfCommand(out char* opstart, out char* opend) {
		opstart = _reading;
		char* theend = _fileEnd;

		char* read = opstart;

		for (; read < theend; read++) {
			char c = *read;

			// For accurate error reporting,
			// line increment needs to be deferred to the caller
			if (c is NewLine) {
				break;

			} else if (c is AsmSyntax.Comment) {
				_reading = read + 1;
				FastRead.ReadUntilLineEnd(ref _reading, theend);
				goto FinishUp;

			} else if (c is AsmSyntax.CommandSeparator && FastRead.ColonIsSeparator(read)) {
				_reading = read + 2;
				goto FinishUp;

			} else if (c is CharDelim) {
				_ = FastRead.SkipToMatchingApos(ref read, theend);

			} else if (c is StringDelim) {
				FastRead.SkipToMatchingQuote(ref read, theend);
			}
		}

		_reading = read;

	FinishUp:
		opend = read;
		FastRead.TrimWhiteSpace(ref opstart, ref opend);

		return opstart != opend;
	}

	/// <returns><see langword="true"/> if theres another comma</returns>
	private protected bool ReadToNextComma(out OperandString stuff) {
		char* theend = _fileEnd;

		FastRead.SkipInlineWhitespace(ref _reading, theend);

		char* read = _reading;

		for (; read < theend; read++) {
			char c = *read;

			if (c is NewLine or AsmSyntax.Comment) {
				break;

			} else if (c is CharDelim) {
				if (FastRead.SkipToMatchingApos(ref read, theend)) continue;
				break;

			} else if (c is StringDelim) {
				if (FastRead.SkipToMatchingQuote(ref read, theend)) continue;
				break;

			} else if (c is '(') { // skip parens, since those may have commas in them for functions and macros
				if (FastRead.SkipToMatchingParenthesis(ref read, theend)) continue;
				break;

			} else if (c is AsmSyntax.CommandSeparator && FastRead.ColonIsSeparator(read)) {
				break;

			} else if (c is ',') {
				stuff = OperandString.CreateTrimmed(_reading, read);
				_reading = read + 1;
				return true;
			}
		}

		stuff = OperandString.CreateTrimmed(_reading, read);
		_reading = read;
		return false;
	}

	private StringBuilder? CaptureBlock(string startBlock, string endBlock, string blockTypeName) {
		StringBuilder ret = new();

		int blockDepth = 1;

		while (blockDepth > 0) {
			if (_reading >= _fileEnd) {
				Error($"Unclosed {blockTypeName} block");
				return null;
			}

			if (!CaptureLine(out CharSpan blockLine)) {
				continue;
			}

			if (IsActualKeyWord(blockLine, endBlock)) {
				if (blockLine.Length > endBlock.Length) {
					Error($"{endBlock} must appear by itself");
				}

				if (--blockDepth is 0) {
					break;
				}

			} else if (IsActualKeyWord(blockLine, startBlock)) {
				blockDepth++;
			}

			ret.Append(blockLine).Append(NewLine);
		}

		return ret;

		static bool IsActualKeyWord(CharSpan checkline, string testString) {
			if (checkline.BeginsWithIgnoreCase(testString)) {
				if (checkline.Length == testString.Length) {
					return true;
				}

				return checkline[testString.Length].IsSkippableSpace;
			}
			return false;
		}
	}

	private bool TryReadAndExplodeStringContents(ref char* stread, char* stend, [NotNullWhen(true)] out string? str) {
		if (FastRead.TryReadOutQuotedString(ref stread, stend, out CharSpan span)) {
			str = ExplodeStringContents(span);
			return true;

		} else {
			str = null;
			return false;
		}
	}

	private bool ReadOutCommaItemsWithParen([NotNullWhen(true)] out List<OperandString>? args) {
		FastRead.SkipInlineWhitespace(ref _reading, _fileEnd);

		if (*_reading is not '(') {
			args = null;
			Error("Missing opening parenthesis");
			return false;
		}

		args = [];
		char* theend = _fileEnd;

		char* read = _reading + 1;
		char* start = read;

		FastRead.SkipInlineWhitespace(ref read, theend);

		if (read < theend && *read is ')') {
			read++;
			_reading = read;
			return true;
		}

		for (; read < theend; read++) {
			char c = *read;

			if (c is StringDelim) {
				if (!FastRead.SkipToMatchingQuote(ref read, theend)) {
					break;
				}

			} else if (c is CharDelim) {
				if (!FastRead.SkipToMatchingApos(ref read, theend)) {
					break;
				}

			} else if (c is '(') { // skip parens, since those may have commas between them
				if (!FastRead.SkipToMatchingParenthesis(ref read, theend)) {
					break;
				}

			} else if (c is ',') {
				args.Add(OperandString.CreateTrimmed(start, read));
				start = read + 1;

			} else if (c is ')') {
				args.Add(OperandString.CreateTrimmed(start, read));
				read++;
				_reading = read;
				return true;

			} else if (c is NewLine or AsmSyntax.Comment) {
				break;

			} else if (c is AsmSyntax.CommandSeparator && FastRead.ColonIsSeparator(read)) {
				break;
			}
		}

		Error("Mismatched parentheses");
		_reading = read;
		args = null;
		return false;
	}

	// TODO add mask functions for AND / OR / XOR
	// TODO maybe turn this into an object return...?
	private bool TryReadStringWithParams(OperandString strArg, [NotNullWhen(true)] out string? strparsed, out SnesEncoder encoding) {
		encoding = _currentEncoder;

		if (strArg.First is not StringDelim) {
			strparsed = null;
			return false;
		}

		var (read, theend) = strArg;

		if (!FastRead.TryReadOutQuotedString(ref read, theend, out CharSpan contents)) {
			strparsed = null;
			return false;
		}

		// we have a string, so check for the next character
		if (FastRead.SkipInlineWhitespaceWithEndCheck(ref read, theend)) {
			strparsed = ExplodeStringContents(contents); // no next character, so it's a normal string
			return true;
		}

		if ((read + 3) >= strArg.End
			 || read[0] is not '/'
			 || read[1] is not '/'
			 || read[2] is not '/') {
			strparsed = null;
			return false;
		}

		strparsed = ExplodeStringContents(contents);

		read += 3;

		if (read == strArg.End) {
			return true;
		}

		bool paddingHappened = false;
		bool casingHappened = false;
		bool encoderHappened = false;

		StringBuilder manipBuilder = new(strparsed);

		Span<char> cmdlbuffer = stackalloc char[10];

		StringSplitter args = new(read, theend);

		StringSplitResult more;

		do {
			more = args.GetNextChar('/', out var cmdWhole);

			if (cmdWhole.IsEmpty) {
				if (!args.AtEnd) {
					Error("Missing command name in string instructions");
				}
				break;
			}

			int i = 0;

			// improve to a search values thing
			while (i < cmdWhole.Length && cmdWhole[i].IsALetter) {
				i++;
			}

			var cmd = cmdWhole[..i];

			if (i is > 0 and < 9) {
				cmd.FastLower(cmdlbuffer);

				var cmdl = cmdlbuffer[..i];

				switch (cmdl) {
					case "upper":
						Recase(char.ToUpper);
						continue;

					case "lower":
						Recase(char.ToLower);
						continue;

					case "pad":
						DoPadding(true);
						continue;

					case "len":
						DoPadding(false);
						continue;

					case "enc":
						if (encoderHappened) {
							Warning("Duplicate encoder command in string");
						}

						if (!HasColonForCommand()) {
							Error("Missing colon in encoder command");
							continue;
						}

						CharSpan encoderName = cmdWhole[i..];

						if (TryGetEncoder(encoderName, out var getEncoder)) {
							encoding = getEncoder;
						} else {
							Error("Encoder does not exist.");
						}
						continue;
				}

				bool HasColonForCommand() {
					return cmdWhole[i++] is ':';
				}

				void DoPadding(bool isPad) {
					if (paddingHappened) {
						Warning("Duplicate resize command in string");
					}

					paddingHappened = true;

					if (!HasColonForCommand()) {
						Error("Missing colon in resize command");
						return;
					}

					char dir = cmdWhole[i];
					int strlen = manipBuilder.Length;

					switch (dir) {
						case 'c' or 'C':
							i++;
							dir = cmdWhole[i];

							bool alignedLeft;
							switch (dir) {
								case 'l' or 'L':
									alignedLeft = false;
									i++;
									break;

								case 'r' or 'R':
									alignedLeft = true;
									i++;
									break;

								// to account for size being next with just 'c'
								case '0' or '1' or '2' or '3' or '4' or '5' or '6' or '7' or '8' or '9':
									alignedLeft = true;
									break;

								default:
									Warning("Bad padding mode");
									return;
							}

							if (!TryGetLength(out int lenArg)) {
								return;
							}

							// already the correct length
							if (strlen == lenArg) {
								return;
							}

							// too short
							if (strlen > lenArg) {
								// padding commands dont resize
								if (!isPad) {
									manipBuilder.Length = lenArg;
								}

								return;
							}

							// otherwise, it's too long
							if (TryGetPadder(out char padChar)) {
								int diff = lenArg - strlen;

								string padStr = new(padChar, diff / 2);

								manipBuilder.Insert(0, padStr);
								manipBuilder.Append(padStr);

								// if they're even, just add to both ends and we're done
								if ((diff & 1) is 1) {
									if (alignedLeft) {
										manipBuilder.Append(padChar);
									} else {
										manipBuilder.Insert(0, padChar);
									}
								}
							}

							return;

						case 'l' or 'L' or 'r' or 'R':
							i++;
							if (!TryGetLength(out lenArg)) {
								return;
							}

							// already the correct length
							if (strlen == lenArg) {
								return;
							}

							// too short
							if (strlen > lenArg) {
								if (!isPad) { // padding commands don't shorten
									manipBuilder.Length = lenArg;
								}

								return;
							}

							// otherwise, it's too long
							if (TryGetPadder(out padChar)) {
								int count = lenArg - strlen;

								if (dir is 'l' or 'L') {
									manipBuilder.Insert(0, new string(padChar, count));
								} else {
									manipBuilder.Append(padChar, count);
								}
							}

							return;

						default:
							Warning("Bad padding mode");
							break;
					}

					bool TryGetPadder(out char padChar) {
						char qcheck = cmdWhole[i++];

						if (qcheck is CharDelim) {
							padChar = cmdWhole[i++];

							if (padChar is CharDelim) {
								padChar = ' ';
								Warning("Bad padding char");
								return false;

							} else if (padChar is EscapeChar) {
								padChar = GetEscapedCharacter(cmdWhole[i++]);
							}

							qcheck = cmdWhole[i++];

							if (qcheck is not CharDelim) {
								Warning("Bad padding char");
								return false;
							}

							return true;
						}

						padChar = ' '; // default to space

						return qcheck is BadChar; // bad char means the end, so we can let it slide
					}

					bool TryGetLength(out int len) {
						if (cmdWhole.TryReadInlineDecimalInteger(ref i, out len)) {
							return true;

						} else {
							Error("Missing length argument in resize command");
							return false;
						}
					}
				}

				void Recase(Func<char, char> transform) {
					if (casingHappened) {
						Warning("Duplicate casing command in string");
					}

					for (int i = 0, len = manipBuilder.Length; i < len; i++) {
						manipBuilder[i] = transform(manipBuilder[i]);
					}

					casingHappened = true;
				}
			}

			Error($"Missing or invalid string argument: {cmd}");

		} while (more is StringSplitResult.MoreContent);

		strparsed = manipBuilder.ToString();
		return true;
	}
}
