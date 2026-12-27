using System;

namespace Windower.Interop;

public class IpcException : Exception {
	public IpcException() {
	}

	public IpcException(String? message) : base(message) {
	}

	public IpcException(String? message, Exception? innerException) : base(message, innerException) {
	}
}
