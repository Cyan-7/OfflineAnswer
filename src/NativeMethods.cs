using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OfflineAnswer;

internal static class NativeMethods
{
	[StructLayout(LayoutKind.Explicit, Size = 40)]
	private struct Input
	{
		[FieldOffset(0)]
		private uint type;

		[FieldOffset(8)]
		private ushort virtualKey;

		[FieldOffset(12)]
		private uint flags;

		internal Input(ushort key, uint flags)
		{
			type = 1u;
			virtualKey = key;
			this.flags = flags;
		}
	}

	private const uint UnicodeText = 13u;

	internal const int MaxQuestionCharacters = 128 * 1024;

	internal static bool KeyIsDown(int key)
	{
		return GetAsyncKeyState(key) < 0;
	}

	internal static void CopySelection()
	{
		Input[] array = new Input[4]
		{
			new Input(17, 0u),
			new Input(67, 0u),
			new Input(67, 2u),
			new Input(17, 2u)
		};
		if (SendInput((uint)array.Length, array, Marshal.SizeOf<Input>()) != array.Length)
		{
			throw new Win32Exception(Marshal.GetLastWin32Error(), "系统未能向当前应用发送 Ctrl+C。");
		}
	}

	internal static bool TryReadNewClipboardText(nint owner, uint previousVersion, out string question, out uint version)
	{
		question = string.Empty;
		version = previousVersion;
		if (GetClipboardSequenceNumber() == previousVersion || !OpenClipboard(owner))
		{
			return false;
		}
		try
		{
			if (GetClipboardSequenceNumber() == previousVersion)
			{
				return false;
			}
			nint clipboardData = GetClipboardData(13u);
			if (clipboardData == IntPtr.Zero)
			{
				return false;
			}
			int len = (int)Math.Min(((UIntPtr)GlobalSize(clipboardData)).ToUInt64() / 2, (ulong)MaxQuestionCharacters + 1);
			nint num = GlobalLock(clipboardData);
			if (num == IntPtr.Zero)
			{
				return false;
			}
			try
			{
				question = Marshal.PtrToStringUni(num, len);
				int num2 = question.IndexOf('\0');
				if (num2 >= 0)
				{
					question = question.Substring(0, num2);
				}
				if (question.Length > MaxQuestionCharacters)
				{
					throw new InvalidOperationException($"所选文字超过 {MaxQuestionCharacters} 字符，请缩短后重试。");
				}
				// Leading whitespace can be part of a program or a literal.
				version = GetClipboardSequenceNumber();
				return !string.IsNullOrWhiteSpace(question);
			}
			finally
			{
				GlobalUnlock(clipboardData);
			}
		}
		finally
		{
			CloseClipboard();
		}
	}

	internal static ClipboardWrite TryWriteClipboardText(nint owner, uint expectedVersion, string answer)
	{
		if (!OpenClipboard(owner))
		{
			return ClipboardWrite.Busy;
		}
		nint num = IntPtr.Zero;
		try
		{
			if (GetClipboardSequenceNumber() != expectedVersion)
			{
				return ClipboardWrite.Changed;
			}
			char[] array = (answer + "\0").ToCharArray();
			num = GlobalAlloc(2u, new UIntPtr((uint)(array.Length * 2)));
			if (num == IntPtr.Zero)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error());
			}
			nint num2 = GlobalLock(num);
			if (num2 == IntPtr.Zero)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error());
			}
			try
			{
				Marshal.Copy(array, 0, num2, array.Length);
			}
			finally
			{
				GlobalUnlock(num);
			}
			if (!EmptyClipboard() || SetClipboardData(13u, num) == IntPtr.Zero)
			{
				throw new Win32Exception(Marshal.GetLastWin32Error(), "系统未能写入剪贴板。");
			}
			num = IntPtr.Zero;
			return ClipboardWrite.Written;
		}
		finally
		{
			if (num != IntPtr.Zero)
			{
				GlobalFree(num);
			}
			CloseClipboard();
		}
	}

	[DllImport("kernel32.dll")]
	internal static extern uint SetErrorMode(uint mode);

	[DllImport("user32.dll", SetLastError = true)]
	internal static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

	[DllImport("user32.dll")]
	internal static extern bool UnregisterHotKey(nint window, int id);

	[DllImport("user32.dll")]
	internal static extern nint GetForegroundWindow();

	[DllImport("user32.dll")]
	private static extern short GetAsyncKeyState(int key);

	internal static bool KeyIsPressed(int key) => GetKeyState(key) < 0;

	[DllImport("user32.dll")]
	private static extern short GetKeyState(int key);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern uint SendInput(uint count, Input[] inputs, int inputSize);

	[DllImport("user32.dll")]
	internal static extern uint GetClipboardSequenceNumber();

	[DllImport("user32.dll")]
	private static extern bool OpenClipboard(nint owner);

	[DllImport("user32.dll")]
	private static extern bool CloseClipboard();

	[DllImport("user32.dll", SetLastError = true)]
	private static extern bool EmptyClipboard();

	[DllImport("user32.dll")]
	private static extern nint GetClipboardData(uint format);

	[DllImport("user32.dll", SetLastError = true)]
	private static extern nint SetClipboardData(uint format, nint data);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalAlloc(uint flags, nuint bytes);

	[DllImport("kernel32.dll")]
	private static extern nint GlobalFree(nint memory);

	[DllImport("kernel32.dll")]
	private static extern nuint GlobalSize(nint memory);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GlobalLock(nint memory);

	[DllImport("kernel32.dll")]
	private static extern bool GlobalUnlock(nint memory);
}
