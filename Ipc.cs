using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading;

namespace Windower.Interop;

/// <summary>
/// A class to handle IPC based communication with Windower addons.
/// </summary>
public unsafe sealed class Ipc : IDisposable {
	/// <summary>
	/// Constructs a handler to send and receive IPC messages to and from the provided addon.
	/// </summary>
	/// <param name="addonId">The ID of the addon to communicate with. Equivalent to the lowercase directory name of the addon. ASCII only, maximum 31 characters.</param>
	/// <param name="listen">Whether or not to listen to incoming messages. If set to false, it won't be able to receive messages, only send them.</param>
	/// <exception cref="ArgumentException">Thrown if the provided addon ID is invalid.</exception>
	/// <exception cref="IpcException">Thrown if no listener can be registered.</exception>
	public Ipc(String addonId, Boolean listen = true) {
		AddonIdBytes = Encoding.ASCII.GetBytes(addonId.ToLowerInvariant());
		if (AddonIdBytes.Length >= AddonIdSize) {
			throw new ArgumentException($"Maximum length for addon id is {AddonIdSize - 1} bytes.");
		}

		if (listen) {
			using var @lock = Lock();

			var empty = new Instance();
			var used = new HashSet<Int32>();
			foreach (var (index, instance) in Instances().Index()) {
				if (instance.Id is not 0) {
					try {
						using var _ = MemoryMappedFile.OpenExisting(MakeName("MMF", instance));
						if (instance.Id < 0) {
							used.Add(instance.Id);
						}
					} catch (FileNotFoundException) {
						InstancesView.Write(index * InstanceSize, ref empty);
					}
				}
			}

			var offset = InstanceSize * Instances().IndexOf(instance => instance.Id is 0) ?? throw new IpcException("No free slots for the IPC listener.");

			Id = -Enumerable.Range(1, Int32.MaxValue).First(id => !used.Contains(-id));

			var name = $"IPC {Id}";

			var thisInstance = new Instance() {
				Id = Id,
			};
			name.CopyTo(new Span<Char>(thisInstance.Name, name.Length));

			InstancesView.Write(offset, ref thisInstance);

			var @event = new EventWaitHandle(false, EventResetMode.AutoReset, MakeName("Event", thisInstance), new NamedWaitHandleOptions() {
				CurrentUserOnly = false,
			});

			var messagesFile = MemoryMappedFile.CreateNew(MakeName("MMF", thisInstance), MessageCount * MessageSize, MemoryMappedFileAccess.ReadWrite, MemoryMappedFileOptions.None, HandleInheritability.Inheritable);
			var messagesView = messagesFile.CreateViewAccessor();

			Listener = new Thread(() => Listen(offset, @event, messagesFile, messagesView, CancellationTokenSource.Token));
			Listener.Start();
		}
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
	public void Send(String message, Int32 pid) =>
		Send(GetBytes(message), pid);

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
		SendInternal(message, Process.GetProcesses().Single(process => process.MainWindowTitle == character).Id);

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

	/// <summary>
	/// Event to receive IPC messages as a byte array.
	/// </summary>
	public event IpcByteEventHandler? Received;

	/// <summary>
	/// Event to receive IPC messages as a UTF-8 string.
	/// </summary>
	public event IpcStringEventHandler? ReceivedString;

	/// <summary>
	/// Delegate to handle receiving IPC events as byte arrays.
	/// </summary>
	/// <param name="message"></param>
	public delegate void IpcByteEventHandler(Byte[] message);

	/// <summary>
	/// Delegate to handle receiving IPC events as UTF-8 strings.
	/// </summary>
	/// <param name="message"></param>
	public delegate void IpcStringEventHandler(String message);

	/// <summary>
	/// Disposes of the IPC handler and cleans up all managed resources.
	/// </summary>
	public void Dispose() {
		CancellationTokenSource.Cancel();
		InstancesView.Dispose();
		InstancesFile.Dispose();
		Mutex.Dispose();
	}

	private void SendInternal(Byte[] data, Int32? pid) {
		if (data.Length >= DataSize) {
			throw new IpcException($"Maximum length for the message is {DataSize} bytes.");
		}

		var message = new Message();
		AddonIdBytes.CopyTo(new Span<Byte>(message.AddonId, AddonIdBytes.Length));
		message.Length = data.Length;
		data.CopyTo(new Span<Byte>(message.Data, data.Length));

		using var @lock = Lock();
		if (!@lock.Locked) {
			return;
		}

		foreach (var (index, instance) in Instances().Index().Where(pair => pid.HasValue && pair.Item.Id == pid.Value || !pid.HasValue && pair.Item.Id is not 0 && pair.Item.Id != Id)) {
			using var messagesFile = MemoryMappedFile.OpenExisting(MakeName("MMF", instance), MemoryMappedFileRights.Write);
			using var messagesView = messagesFile.CreateViewAccessor();

			messagesView.Write(instance.Index * MessageSize, ref message);
			var updated = instance with {
				Index = (instance.Index + 1) % MessageCount,
			};
			InstancesView.Write(index * InstanceSize, ref updated);

			using var instanceEvent = EventWaitHandle.OpenExisting(MakeName("Event", instance));
			instanceEvent.Set();
		}
	}

	private void Listen(Int32 instanceOffset, EventWaitHandle @event, MemoryMappedFile messagesFile, MemoryMappedViewAccessor messagesView, CancellationToken token) {
		using (@event)
		using (messagesFile)
		using (messagesView) {
			var messageIndex = 0;
			while (!token.IsCancellationRequested) {
				using (var @lock = Lock()) {
					if (!@lock.Locked) {
						return;
					}

					InstancesView.Read<Instance>(instanceOffset, out var instance);
					while (messageIndex != instance.Index) {
						messagesView.Read<Message>(messageIndex * MessageSize, out var message);
						messageIndex = (messageIndex + 1) % MessageCount;
						var sender = new Span<Byte>(message.AddonId, AddonIdSize).TrimEnd((Byte) 0).ToArray();
						if (!sender.SequenceEqual(AddonIdBytes)) {
							continue;
						}

						var data = new Span<Byte>(message.Data, message.Length).ToArray();
						Received?.Invoke(data);
						ReceivedString?.Invoke(Encoding.UTF8.GetString(data));
					}
				}

				WaitHandle.WaitAny([@event, token.WaitHandle]);
			}
		}
	}

	private static String MakeName(String tag) =>
		$"{Prefix} {tag}";

	private static String MakeName(String tag, Instance instance) =>
		$"{Prefix} {tag} {new Span<Char>(instance.Name, InstanceNameSize).TrimEnd('\0')}";

	private const String Prefix = @"Local\Windower";

	private readonly Byte[] AddonIdBytes;

	private static readonly MemoryMappedFile InstancesFile = MemoryMappedFile.CreateOrOpen(MakeName("MMF IPC Instances"), sizeof(Instance) * InstanceCount, MemoryMappedFileAccess.ReadWrite);
	private static readonly MemoryMappedViewAccessor InstancesView = InstancesFile.CreateViewAccessor();
	private static readonly Mutex Mutex = new(MakeName("Mutex IPC"), new() {
		CurrentUserOnly = false,
	});

	private readonly Int32 Id;
	private readonly CancellationTokenSource CancellationTokenSource = new();
	private readonly Thread? Listener = null;

	private static Byte[] GetBytes(String text) =>
		Encoding.UTF8.GetBytes(text);

	private static IEnumerable<Instance> Instances() {
		foreach (var index in Enumerable.Range(0, InstanceCount)) {
			InstancesView.Read<Instance>(index * InstanceSize, out var instance);
			yield return instance;
		}
	}

	private MutexWrapper Lock() =>
		new(Mutex, CancellationTokenSource.Token);

	private class MutexWrapper : IDisposable {
		public MutexWrapper(Mutex mutex, CancellationToken token) {
			Mutex = mutex;
			try {
				var handles = new[] { Mutex, token.WaitHandle };
				if (handles[WaitHandle.WaitAny(handles)] != token.WaitHandle) {
					Locked = true;
				}
			} catch (AbandonedMutexException) {
				Locked = true;
			}
		}

		public void Dispose() {
			Mutex.ReleaseMutex();
			Locked = false;
		}

		public Boolean Locked { get; private set; } = false;

		private readonly Mutex Mutex;
	}

	// The following must match Windower's internal definitions

	private struct Instance {
		public Int32 Id;
		public UInt32 Index;
		public fixed Char Name[InstanceNameSize];
	}

	private static readonly Int32 InstanceSize = sizeof(Instance);
	private const Int32 InstanceCount = 100;
	private const Int32 InstanceNameSize = 0x10;

	private struct Message {
		public fixed Byte AddonId[AddonIdSize];
		public Int32 Length;
		public fixed Byte Data[DataSize];
	}

	private const Int32 MessageSize = 0x800;
	private const Int32 MessageCount = 0x10;
	private const Int32 AddonIdSize = 0x20;
	private const Int32 DataLengthSize = sizeof(Int32);
	private const Int32 DataSize = MessageSize - AddonIdSize - DataLengthSize;
}
