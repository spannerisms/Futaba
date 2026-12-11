namespace Futaba;

/// <summary>
/// This class keeps short assembly tokens self-documenting.
/// </summary>
internal static class AsmSyntax {
	internal const char
		SublabelDelimiter = '.',
		SymbolContextAccess = ':',
		InternalVarDistinguisher = ':',
		VarToken = '!',
		CommandSeparator = ':',

		Immediate = '#',
		A = 'A',
		X = 'X',
		Y = 'Y',
		S = 'S',

		IndirectLongOpen = '[',
		IndirectLongClose = ']',

		RepeatOp = '#',
		BranchLiteral = '#',

		BROP = '*',
		JNOP = '&',
		BTYS = '<',

		Indexer65816 = ',',
		IndexerSPC700 = '+',

		Comment = ';';

	internal const string InternalVariableInvoke = "!:";
}
