namespace HantekDso.Core.Protocol;

/// <summary>Base class for expected oscilloscope and transport failures.</summary>
public class DsoException : Exception
{
    public DsoException(string message) : base(message) { }
    public DsoException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The scope could not be found or the USB driver could not be opened.</summary>
public sealed class DsoConnectionException : DsoException
{
    public DsoConnectionException(string message) : base(message) { }
    public DsoConnectionException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>An operating-system USB read/write failed.</summary>
public class DsoTransportException : DsoException
{
    public DsoTransportException(string message) : base(message) { }
    public DsoTransportException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>The scope did not answer within the expected time. Safe to retry for idempotent requests.</summary>
public sealed class DsoTimeoutException : DsoException
{
    public DsoTimeoutException(string message) : base(message) { }
}

/// <summary>The scope answered with malformed data or an error status.</summary>
public class DsoProtocolException : DsoException
{
    public DsoProtocolException(string message) : base(message) { }
}

public sealed class DsoChecksumException : DsoProtocolException
{
    public DsoChecksumException(string message) : base(message) { }
}

/// <summary>A settings write was refused to protect the scope from unsupported or unsafe values.</summary>
public sealed class DsoSafetyException : DsoException
{
    public DsoSafetyException(string message) : base(message) { }
}

/// <summary>The scope had no waveform data (channel off, or acquisition stopped).</summary>
public sealed class DsoNoDataException : DsoException
{
    public DsoNoDataException(string message) : base(message) { }
}

/// <summary>An operation needing a live scope connection was called while disconnected.</summary>
public sealed class DsoNotConnectedException : DsoException
{
    public DsoNotConnectedException(string message = "No oscilloscope is connected. Use connect_scope first.") : base(message) { }
}

/// <summary>The connected firmware/transport does not support a requested operation (for example full-buffer capture on an unknown build).</summary>
public sealed class DsoUnsupportedException : DsoException
{
    public DsoUnsupportedException(string message) : base(message) { }
}
