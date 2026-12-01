namespace Futaba;

/// <summary>
/// The exception thrown when an assembler needs to abort immediately and fail fast.
/// </summary>
public sealed class AssemblyAbortedException : Exception {
	/// <summary>
	/// Indicates the reason assembly was aborted.
	/// </summary>
	public AbortReason Reason { get; }

	internal AssemblyAbortedException(string message, AbortReason reason) : base(message) {
		Reason = reason;
	}
}

/// <summary>
/// Specifies the reason assembly was aborted.
/// </summary>
public enum AbortReason {
	/// <summary>
	/// No information given.
	/// </summary>
	Unspecified = 0,

	/// <summary>
	/// The user-specified maximum number of errors was reached.
	/// </summary>
	TooManyErrors,

	/// <summary>
	/// The maximum recursion depth for source files/macros was reached.
	/// </summary>
	RecursionLimit,
}
