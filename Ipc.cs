using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Windower.Interop;

/// <summary>
/// A class to handle IPC based communication with Windower addons.
/// </summary>
public unsafe sealed class Ipc : IDisposable {
	/// <summary>
	/// Constructs the handler to communicate with the provided addon.
	/// </summary>
	/// <param name="addonId">The ID of the addon to communicate with. Equivalent to the lowercase directory name of the addon. ASCII only, maximum 31 characters.</param>
	/// <exception cref="ArgumentException">Thrown if the provided addon ID is invalid.</exception>
	public Ipc(String addonId) {
		var bytes = Encoding.ASCII.GetBytes(addonId.ToLowerInvariant());
		if (bytes.Length >= AddonIdSize) {
			throw new ArgumentException($"Maximum length for addon id is {AddonIdSize - 1} bytes.");
		}

		AddonIdBytes = new Byte[AddonIdSize];
		bytes.CopyTo(AddonIdBytes);
	}

	/// <summary>
	/// Sends a UTF-8 encoded message to the instance of the specified character.
	/// </summary>
	/// <param name="message">The message to send.</param>
	/// <param name="character">The character to send it to.</param>
	public void Send(String message, String character) =>
		Send(GetBytes(message), character);

	/// <summary>
	/// Sends a UTF-8 encoded message to the instance with the specified process ID.
	/// </summary>
	/// <param name="message">The message to send.</param>
	/// <param name="pid">The ID of the process to send it to.</param>
	public void Send(String message, Int32 pid) {
		Send(GetBytes(message), pid);
	}

	/// <summary>
	/// Sends a UTF-8 encoded message to all running instances.
	/// </summary>
	/// <param name="message">The message to send.</param>
	public void Send(String message) =>
		Send(GetBytes(message));

	/// <summary>
	/// Sends a binary message to the instance of the specified character.
	/// </summary>
	/// <param name="message">The message to send.</param>
	/// <param name="character">The character to send it to.</param>
	public void Send(Byte[] message, String character) =>
		SendInternal(message, GetPid(character));

	/// <summary>
	/// Sends a binary message to the instance with the specified process ID.
	/// </summary>
	/// <param name="message">The message to send.</param>
	/// <param name="pid">The ID of the process to send it to.</param>
	public void Send(Byte[] message, Int32 pid) =>
		SendInternal(message, pid);

	/// <summary>
	/// Sends a binary message to all running instances.
	/// </summary>
	/// <param name="message">The message to send.</param>
	public void Send(Byte[] message) =>
		SendInternal(message, null);

	public void Dispose() {
		Mutex.Dispose();
	}

	private void SendInternal(Byte[] data, Int32? pid) {
		if (data.Length >= DataSize) {
			throw new InvalidDataException($"Maximum length for the message is {DataSize} bytes.");
		}

		try {
			Mutex.WaitOne();
		} catch (AbandonedMutexException) {
			// Irrelevant
		}

		try {
			using var instancesFile = MemoryMappedFile.CreateOrOpen(@"Local\Windower MMF IPC Instances", sizeof(Instance) * InstanceCount, MemoryMappedFileAccess.ReadWrite);
			using var instancesView = instancesFile.CreateViewAccessor();
			for (var i = 0; i < InstanceCount; ++i) {
				instancesView.Read<Instance>(i * sizeof(Instance), out var instance);
				if (instance.Id == 0 || pid.HasValue && instance.Id != pid.Value) {
					continue;
				}

				var name = new String(instance.Name, 0, InstanceNameSize).TrimEnd('\0');
				using var instanceFile = MemoryMappedFile.OpenExisting(@"Local\Windower MMF " + name, MemoryMappedFileRights.Write);
				using var instanceView = instanceFile.CreateViewAccessor();
				var offset = instance.Index * sizeof(Message);
				instanceView.WriteArray(offset, Zeroes, 0, Zeroes.Length);

				instanceView.WriteArray(offset, AddonIdBytes, 0, AddonIdBytes.Length);
				instanceView.Write(offset + AddonIdSize, data.Length);
				instanceView.WriteArray(offset + AddonIdSize + DataLengthSize, data, 0, data.Length);

				instancesView.Write(IndexOffset, (instance.Index + 1) % MessageCount);

				using var instanceEvent = EventWaitHandle.OpenExisting(@"Local\Windower Event " + name);
				instanceEvent.Set();
				break;
			}
		} finally {
			Mutex.ReleaseMutex();
		}
	}

	private readonly Byte[] AddonIdBytes;

	private static readonly Mutex Mutex = new(@"Local\Windower Mutex IPC", new() {
		CurrentUserOnly = false,
	});

	private static readonly IntPtr IndexOffset = Marshal.OffsetOf<Instance>(nameof(Instance.Index));

	private static readonly Byte[] Zeroes = [.. Enumerable.Range(0, sizeof(Message)).Select(_ => (Byte) 0)];

	private static Byte[] GetBytes(String text) =>
		Encoding.UTF8.GetBytes(text);

	private static Int32 GetPid(String character) =>
		Process.GetProcesses().Single(process => process.MainWindowTitle == character).Id;

	// The following must match Windower's internal definitions

	private struct Instance {
		public UInt32 Id;
		public UInt32 Index;
		public fixed Char Name[InstanceNameSize];
	}

	private struct Message {
		public fixed Byte AddonId[AddonIdSize];
		public UInt32 Length;
		public fixed Byte Data[DataSize];
	}

	private const Int32 InstanceCount = 100;
	private const Int32 MessageCount = 0x10;

	private const Int32 InstanceNameSize = 0x10;
	private const Int32 AddonIdSize = 0x20;
	private const Int32 DataLengthSize = sizeof(Int32);
	private const Int32 DataSize = 0x800 - AddonIdSize - DataLengthSize;
}
