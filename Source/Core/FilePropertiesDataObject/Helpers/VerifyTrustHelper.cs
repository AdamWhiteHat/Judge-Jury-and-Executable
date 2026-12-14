using System;
using System.Runtime.InteropServices;

namespace FilePropertiesDataObject.Helpers
{
	public static class VerifyTrustHelper
	{
		private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new Guid("{00AAC56B-CD44-11d0-8CC2-00C04FC295EE}");

		public static bool IsTrusted(string fileName)
		{
			return GetTrustResult(fileName) == 0;
		}

		#region Private Members

		/// <summary>
		/// Calls WinVerifyTrust on the signature embedded in the file.
		/// Returns 0 when the file is trusted, otherwise the HRESULT (e.g. TRUST_E_NOSIGNATURE).
		/// </summary>
		private static uint GetTrustResult(string fileName)
		{
			if (string.IsNullOrEmpty(fileName))
			{
				throw new ArgumentNullException(nameof(fileName));
			}

			WINTRUST_FILE_INFO fileInfo = new WINTRUST_FILE_INFO()
			{
				cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
				pcwszFilePath = fileName,
				hFile = IntPtr.Zero,
				pgKnownSubject = IntPtr.Zero
			};

			// WINTRUST_DATA points at the file info through an unmanaged pointer, so the file info
			// (and the native copy of its path string) has to be marshaled by hand and freed by hand.
			IntPtr pFileInfo = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
			bool fileInfoMarshaled = false;
			try
			{
				Marshal.StructureToPtr(fileInfo, pFileInfo, false);
				fileInfoMarshaled = true;

				WINTRUST_DATA data = new WINTRUST_DATA()
				{
					cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
					pPolicyCallbackData = IntPtr.Zero,
					pSIPClientData = IntPtr.Zero,
					dwUIChoice = UiChoice.NoUI,
					fdwRevocationChecks = RevocationCheckFlags.None,
					dwUnionChoice = UnionChoice.File,
					pInfoStruct = pFileInfo,
					// Ignore: WinVerifyTrust keeps no state, so no StateAction.Close call is needed.
					dwStateAction = StateAction.Ignore,
					hWVTStateData = IntPtr.Zero,
					pwszURLReference = IntPtr.Zero,
					dwProvFlags = TrustProviderFlags.Safer,
					dwUIContext = UIContext.Execute
				};

				Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
				return WinVerifyTrust(IntPtr.Zero, ref action, ref data);
			}
			finally
			{
				if (fileInfoMarshaled)
				{
					// Frees the native copy of pcwszFilePath that StructureToPtr allocated.
					Marshal.DestroyStructure(pFileInfo, typeof(WINTRUST_FILE_INFO));
				}
				Marshal.FreeHGlobal(pFileInfo);
			}
		}

		[DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true, SetLastError = false)]
		private static extern uint WinVerifyTrust(IntPtr hWnd, [In] ref Guid pgActionID, [In, Out] ref WINTRUST_DATA pWVTData);

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		private struct WINTRUST_FILE_INFO
		{
			public uint cbStruct;
			[MarshalAs(UnmanagedType.LPWStr)]
			public string pcwszFilePath;
			public IntPtr hFile;
			public IntPtr pgKnownSubject;
		}

		// Blittable (only integers, enums and pointers), so it is pinned and passed directly
		// to WinVerifyTrust with nothing allocated or copied.
		[StructLayout(LayoutKind.Sequential)]
		private struct WINTRUST_DATA
		{
			public uint cbStruct;
			public IntPtr pPolicyCallbackData;
			public IntPtr pSIPClientData;
			public UiChoice dwUIChoice;
			public RevocationCheckFlags fdwRevocationChecks;
			public UnionChoice dwUnionChoice;
			public IntPtr pInfoStruct;
			public StateAction dwStateAction;
			public IntPtr hWVTStateData;
			public IntPtr pwszURLReference;
			public TrustProviderFlags dwProvFlags;
			public UIContext dwUIContext;
		}

		private enum UnionChoice
		{
			File = 1,
			Catalog,
			Blob,
			Signer,
			Cert
		};
		private enum UiChoice
		{
			All = 1,
			NoUI,
			NoBad,
			NoGood
		};
		private enum RevocationCheckFlags
		{
			None = 0,
			WholeChain
		};
		private enum StateAction
		{
			Ignore = 0,
			Verify,
			Close,
			AutoCache,
			AutoCacheFlush
		};
		private enum TrustProviderFlags
		{
			UseIE4Trust = 1,
			NoIE4Chain = 2,
			NoPolicyUsage = 4,
			RevocationCheckNone = 16,
			RevocationCheckEndCert = 32,
			RevocationCheckChain = 64,
			RecovationCheckChainExcludeRoot = 128,
			Safer = 256,
			HashOnly = 512,
			UseDefaultOSVerCheck = 1024,
			LifetimeSigning = 2048
		};
		private enum UIContext
		{
			Execute = 0,
			Install
		};

		#endregion
	}
}
