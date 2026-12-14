using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using PeNet;
using System.Security.Cryptography.X509Certificates;

namespace FilePropertiesDataObject
{
	public class PeDataObject
	{
		public string SHA256Hash { get; private set; }
		public string SHA1Hash { get; private set; }
		public string MD5Hash { get; private set; }

		public string ImpHash { get; private set; }
		public bool IsDll { get; private set; }
		public bool IsExe { get; private set; }
		public bool IsDriver { get; private set; }
		public bool IsSigned { get; private set; }

		public bool IsSignatureValid { get; private set; }
		public bool IsValidCertChain { get; private set; }

		public DateTime CompileDate { get; private set; }

		public int BinaryType { get; private set; }

		public X509Certificate2 Certificate { get; private set; }

		/// <summary>The file's version resource, read from its bytes; null when it has none.</summary>
		public Helpers.VersionResource VersionInfo { get; private set; }

		public static PeDataObject TryGetPeDataObject(byte[] fileBytes)
		{
			return Internal_TryGetPeDataObject(null, fileBytes);
		}

		public static PeDataObject TryGetPeDataObject(string filename)
		{
			return Internal_TryGetPeDataObject(filename, null);
		}

		private static PeDataObject Internal_TryGetPeDataObject(string filename, byte[] fileBytes)
		{
			if (filename == null && (fileBytes == null || fileBytes.Length == 0))
			{
				return null;
			}

			try
			{
				byte[] bytes = fileBytes ?? File.ReadAllBytes(filename);
				PeFile peFile;
				if (PeFile.TryParse(bytes, out peFile))
				{
					return new PeDataObject(peFile, bytes);
				}
			}
			catch
			{ }

			return null;
		}

		private static string Upper(string value)
		{
			return string.IsNullOrWhiteSpace(value) ? value : value.ToUpperInvariant();
		}

		private PeDataObject(PeFile peFile, byte[] fileBytes)
		{
			this.SHA256Hash = Upper(peFile.Sha256);
			this.SHA1Hash = Upper(peFile.Sha1);
			this.MD5Hash = Upper(peFile.Md5);
			this.ImpHash = Upper(peFile.ImpHash);

			this.IsDll = peFile.IsDll;
			this.IsExe = peFile.IsExe;
			this.IsDriver = peFile.IsDriver;
			this.IsSigned = peFile.IsAuthenticodeSigned;
			this.IsSignatureValid = peFile.HasValidAuthenticodeSignature;
			this.Certificate = peFile.SigningAuthenticodeCertificate;

			if (this.Certificate != null)
			{
				this.IsValidCertChain = this.Certificate.Verify();
			}

			// From the file's bytes, not through PeNet's resource parser
			this.VersionInfo = Helpers.VersionInfoHelper.Read(fileBytes);

			if (IsExe || IsDll || IsDriver)
			{
				// PeNet 2.3 and later read this from the optional header's magic (1.x only tested for an x86 machine)
				this.BinaryType = peFile.Is32Bit ? 32 : peFile.Is64Bit ? 64 : 0;
			}

			var fileHeader = peFile.ImageNtHeaders?.FileHeader;
			if (fileHeader != null)
			{
				this.CompileDate = DateTimeOffset.FromUnixTimeSeconds(fileHeader.TimeDateStamp).DateTime;
			}
		}
	}
}
