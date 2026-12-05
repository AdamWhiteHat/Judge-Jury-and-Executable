using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace FilePropertiesDataObject.Helpers
{
	/// <summary>
	/// The version information of a PE file, read from its own RT_VERSION resource.
	/// </summary>
	/// <remarks>
	/// The Windows shell, which FileProperties asks first, chooses its property handler by file
	/// extension: it gives version strings only for .exe, .dll, .sys, .cpl, .ocx (and .rll where an
	/// installed program registers it). Every other PE file (.mui, .scr, .drv, .ax, .com, .efi, .pyd,
	/// .node, .winmd, a file with no extension ...) came back with none, and so did some DLLs in
	/// Windows' own folders. Reading the resource from the file's bytes works for any PE file, whatever
	/// its name, and also for files read through the MFT that the shell cannot open.
	///
	/// Ported from FileHashScanner (Pe/PeImage.cs and Pe/PeResources.cs: VersionTables, PickTable,
	/// ParseVersionTables, ParseDirectory, pefile's RVA rules), so both tools read the same resource
	/// and string table. The headers are read here and not taken from PeNet 1.6.1, which lays out
	/// every non-x86 file as PE32+ and so misses the resources of 32-bit ARM files.
	/// </remarks>
	public sealed class VersionResource
	{
		/// <summary>The string table Windows reads, keyed case-insensitively ("CompanyName", "ProductName" ...).</summary>
		public IReadOnlyDictionary<string, string> Strings { get; internal set; }

		/// <summary>The key of that table as written in the file ("040904B0"), or "" when no table was found.</summary>
		public string TableKey { get; internal set; }

		/// <summary>VS_FIXEDFILEINFO's file version as "a.b.c.d", the form the shell shows; null when missing.</summary>
		public string FileVersionNumber { get; internal set; }

		/// <summary>True when the table has any string.</summary>
		public bool HasStrings { get { return Strings != null && Strings.Count > 0; } }

		public string Get(string key)
		{
			string value;
			return Strings != null && Strings.TryGetValue(key, out value) ? value ?? "" : "";
		}

		/// <summary>The VarFileInfo\Translation entries ("040904B0"), in order.</summary>
		public IReadOnlyList<string> Translations { get; internal set; }

		/// <summary>
		/// The languages as the shell's System.Language shows them: Windows' name for each translation's
		/// language ("English (United States)", "Language Neutral"), joined with ", "; the table's
		/// language when there is no translation; "" when neither is known.
		/// </summary>
		public string LanguageDisplayName
		{
			get
			{
				IEnumerable<string> keys = Translations != null && Translations.Count > 0
					? Translations
					: new[] { TableKey ?? "" };
				var names = new List<string>();
				foreach (string key in keys)
				{
					uint langId;
					if (key.Length != 8 || !uint.TryParse(key.Substring(0, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out langId))
					{
						continue;
					}
					string name = LanguageName(langId);
					if (name.Length > 0 && !names.Contains(name))
					{
						names.Add(name);
					}
				}
				return string.Join(", ", names);
			}
		}

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "VerLanguageNameW")]
		private static extern uint VerLanguageName(uint wLang, StringBuilder szLang, uint cchLang);

		private static string LanguageName(uint langId)
		{
			try
			{
				var name = new StringBuilder(256);
				uint length = VerLanguageName(langId, name, (uint)name.Capacity);
				return length > 0 ? name.ToString() : "";
			}
			catch (Exception)
			{
				return "";
			}
		}
	}

	public static class VersionInfoHelper
	{
		private const int RtVersion = 16;
		private const uint LanguageNeutral = 0x0000;
		private const uint LanguageEnglishUs = 0x0409;
		private const uint FixedFileInfoSignature = 0xFEEF04BD;
		private const int FixedFileInfoLength = 52;
		private const int MaxVersionResourceLength = 1 << 16;
		private const int MaxSections = 0x800;
		private const int MaxResourceDepth = 32;
		private const int MaxResourceEntries = 0x8000;
		private const int MaxAllowedEntries = 4096;
		private static readonly string[] FallbackTables = { "040904B0", "040904E4", "04090000" };

		private sealed class VersionInfo
		{
			public uint Language;
			public string FileVersionNumber;
			public readonly List<KeyValuePair<string, Dictionary<string, string>>> Tables = new List<KeyValuePair<string, Dictionary<string, string>>>();
			public readonly List<string> Translations = new List<string>();

			public bool HasStrings { get { return Tables.Any(t => t.Value.Count > 0); } }
		}

		/// <summary>
		/// The version information Windows reads on an English (US) system, or null when the file is
		/// not a PE file or has no version resource. Of the version resources that have strings: the
		/// language-neutral one, else US English, else the first; when none has strings, the first with a
		/// file version number. Never throws.
		/// </summary>
		public static VersionResource Read(byte[] file)
		{
			try
			{
				Image pe = Image.TryParse(file);
				return pe == null ? null : Read(pe);
			}
			catch (Exception)
			{
				return null;
			}
		}

		private static VersionResource Read(Image pe)
		{
			VersionInfo first = null, english = null, numberOnly = null;
			foreach (Tuple<uint, uint, uint> data in VersionResources(pe))
			{
				byte[] block = pe.GetData(data.Item2, (int)Math.Min(data.Item3, MaxVersionResourceLength));
				if (block == null)
				{
					continue;
				}

				var info = new VersionInfo { Language = data.Item1 };
				ParseVersionTables(block, info);
				if (!info.HasStrings)
				{
					if (info.FileVersionNumber != null && numberOnly == null)
					{
						numberOnly = info;
					}
					continue;
				}
				if (info.Language == LanguageNeutral)
				{
					english = info;
					break;
				}
				if (info.Language == LanguageEnglishUs && english == null)
				{
					english = info;
				}
				if (first == null)
				{
					first = info;
				}
			}

			VersionInfo chosen = english ?? first ?? numberOnly;
			if (chosen == null)
			{
				return null;
			}

			string tableKey;
			Dictionary<string, string> table = PickTable(chosen, out tableKey);
			return new VersionResource
			{
				Strings = table,
				TableKey = tableKey,
				Translations = chosen.Translations,
				FileVersionNumber = chosen.FileVersionNumber
			};
		}

		#region PE headers and RVAs (pefile's rules, as FileHashScanner's PeImage)

		private sealed class Section
		{
			public uint VirtualSize;
			public uint VirtualAddress;
			public uint SizeOfRawData;
			public uint PointerToRawData;
			public uint? NextVirtualAddress;
		}

		private sealed class Image
		{
			public byte[] Bytes;
			public uint SectionAlignment;
			public uint FileAlignment;
			public uint ResourceRva;
			public List<Section> Sections;
			public long HeaderLength;

			public static Image TryParse(byte[] d)
			{
				if (d == null || d.Length < 64 || d[0] != 'M' || d[1] != 'Z')
				{
					return null;
				}
				long lfanew = BitConverter.ToUInt32(d, 0x3C);
				if (lfanew + 24 > d.Length || BitConverter.ToUInt32(d, (int)lfanew) != 0x00004550)
				{
					return null;
				}
				int numberOfSections = BitConverter.ToUInt16(d, (int)lfanew + 6);
				int sizeOfOptionalHeader = BitConverter.ToUInt16(d, (int)lfanew + 20);

				// pefile accepts an optional header cut short (from 69 bytes on) and pads it with zeros.
				long optionalOffset = lfanew + 24;
				long available = Math.Min(0x200, d.Length - optionalOffset);
				if (available < 69)
				{
					return null;
				}
				var optional = new byte[Math.Max(available, 240)];
				Buffer.BlockCopy(d, (int)optionalOffset, optional, 0, (int)available);
				bool is64 = BitConverter.ToUInt16(optional, 0) == 0x20B;
				if (is64 && available < 73)
				{
					return null;
				}

				var pe = new Image
				{
					Bytes = d,
					SectionAlignment = BitConverter.ToUInt32(optional, 32),
					FileAlignment = BitConverter.ToUInt32(optional, 36)
				};

				// The resource table is data directory 2, read from the file itself.
				uint numberOfRvaAndSizes = BitConverter.ToUInt32(optional, is64 ? 108 : 92);
				long resourceEntry = optionalOffset + (is64 ? 112 : 96) + 2 * 8;
				if (Math.Min(numberOfRvaAndSizes & 0x7FFFFFFF, 16) > 2 && resourceEntry + 4 <= d.Length)
				{
					pe.ResourceRva = BitConverter.ToUInt32(d, (int)resourceEntry);
				}

				long sectionsOffset = optionalOffset + sizeOfOptionalHeader;
				var sections = new List<Section>();
				for (int i = 0; i < numberOfSections && i < MaxSections; i++)
				{
					long at = sectionsOffset + 40L * i;
					if (at + 40 > d.Length)
					{
						break;
					}
					bool empty = true;
					for (int b = 0; b < 40 && empty; b++)
					{
						empty = d[at + b] == 0;
					}
					if (empty)
					{
						break;
					}
					sections.Add(new Section
					{
						VirtualSize = BitConverter.ToUInt32(d, (int)at + 8),
						VirtualAddress = BitConverter.ToUInt32(d, (int)at + 12),
						SizeOfRawData = BitConverter.ToUInt32(d, (int)at + 16),
						PointerToRawData = BitConverter.ToUInt32(d, (int)at + 20)
					});
				}
				pe.Sections = sections.OrderBy(s => s.VirtualAddress).ToList(); // stable, like Python's sort
				for (int i = 0; i + 1 < pe.Sections.Count; i++)
				{
					pe.Sections[i].NextVirtualAddress = pe.Sections[i + 1].VirtualAddress;
				}

				long tableEnd = numberOfSections > 0 && sections.Count > 0 ? sectionsOffset + 40L * numberOfSections : sectionsOffset;
				long lowest = pe.Sections.Where(s => s.PointerToRawData > 0)
					.Select(s => pe.AdjustFileAlignment(s.PointerToRawData))
					.DefaultIfEmpty(0)
					.Min();
				long header = lowest == 0 || lowest < tableEnd ? tableEnd : lowest;
				pe.HeaderLength = Math.Min(header, d.Length);
				return pe;
			}

			public long AdjustFileAlignment(uint value)
			{
				return FileAlignment < 0x200 ? value : value / 0x200 * 0x200L;
			}

			private long AdjustSectionAlignment(uint value)
			{
				uint alignment = SectionAlignment < 0x1000 ? FileAlignment : SectionAlignment;
				if (alignment != 0 && value % alignment != 0)
				{
					return (long)alignment * (value / alignment);
				}
				return value;
			}

			/// <summary>
			/// pefile's get_data(rva, length): from the section holding the RVA (raw data only, never past
			/// the section's raw end), else from the headers or the same offset in the file. Null when the
			/// RVA is outside every section and past the end of the file.
			/// </summary>
			public byte[] GetData(ulong rva, int length)
			{
				foreach (Section section in Sections)
				{
					long rawStart = AdjustFileAlignment(section.PointerToRawData);
					long start = AdjustSectionAlignment(section.VirtualAddress);
					// contains_rva: a raw size running past the end of the file is not trusted.
					long size = Bytes.Length - rawStart < section.SizeOfRawData
						? section.VirtualSize
						: Math.Max(section.SizeOfRawData, section.VirtualSize);
					if (section.NextVirtualAddress.HasValue && section.NextVirtualAddress.Value > section.VirtualAddress
						&& start + size > section.NextVirtualAddress.Value)
					{
						size = section.NextVirtualAddress.Value - start;
					}
					if (rva < (ulong)Math.Max(start, 0) || (long)rva >= start + size)
					{
						continue;
					}

					long offset = (long)rva - start + rawStart;
					long end = Math.Min(Math.Min(offset + length, (long)section.PointerToRawData + section.SizeOfRawData), Bytes.Length);
					return offset < 0 || offset >= end ? new byte[0] : Copy(offset, end - offset);
				}

				if (rva < (ulong)HeaderLength || rva < (ulong)Bytes.Length)
				{
					long limit = rva < (ulong)HeaderLength ? HeaderLength : Bytes.Length;
					return Copy((long)rva, Math.Min((long)rva + length, limit) - (long)rva);
				}
				return null;
			}

			private byte[] Copy(long offset, long count)
			{
				if (offset < 0 || offset >= Bytes.Length || count <= 0)
				{
					return new byte[0];
				}
				count = Math.Min(count, Bytes.Length - offset);
				var data = new byte[count];
				Buffer.BlockCopy(Bytes, (int)offset, data, 0, (int)count);
				return data;
			}
		}

		#endregion

		#region Resource directory (pefile's parse_resources_directory, as FileHashScanner's PeResources)

		private sealed class Entry
		{
			public uint Name;
			public bool IsNamed;
			public List<Entry> Directory;
			public uint DataRva;
			public uint DataSize;
			public bool HasData;
		}

		/// <summary>(language, data RVA, data size) of each RT_VERSION resource, in file order.</summary>
		private static IEnumerable<Tuple<uint, uint, uint>> VersionResources(Image pe)
		{
			if (pe.ResourceRva == 0)
			{
				yield break;
			}
			int totalEntries = 0;
			List<Entry> root = ParseDirectory(pe, pe.ResourceRva, pe.ResourceRva, 0, new List<ulong> { pe.ResourceRva }, ref totalEntries);
			if (root == null)
			{
				yield break;
			}
			foreach (Entry typeEntry in root)
			{
				if (typeEntry.IsNamed || typeEntry.Name != RtVersion || typeEntry.Directory == null)
				{
					continue;
				}
				foreach (Entry named in typeEntry.Directory)
				{
					if (named.Directory == null)
					{
						continue;
					}
					foreach (Entry lang in named.Directory)
					{
						if (lang.HasData)
						{
							yield return Tuple.Create(lang.IsNamed ? uint.MaxValue : lang.Name, lang.DataRva, lang.DataSize);
						}
					}
				}
			}
		}

		private static List<Entry> ParseDirectory(Image pe, ulong rva, ulong baseRva, int level, List<ulong> dirs, ref int totalEntries)
		{
			if (level > MaxResourceDepth)
			{
				return null;
			}
			byte[] header = pe.GetData(rva, 16);
			if (header == null || header.Length < 16)
			{
				return null;
			}
			int count = BitConverter.ToUInt16(header, 12) + BitConverter.ToUInt16(header, 14);
			rva += 16;
			if (count > MaxAllowedEntries)
			{
				return null;
			}
			totalEntries += count;
			if (totalEntries > MaxResourceEntries)
			{
				return null;
			}

			var entries = new List<Entry>();
			ulong lastNameBegin = 0, lastNameEnd = 0;
			bool haveLastName = false;
			for (int i = 0; i < count; i++)
			{
				byte[] raw = pe.GetData(rva, 8);
				if (raw == null || raw.Length < 8)
				{
					break;
				}
				uint name = BitConverter.ToUInt32(raw, 0);
				uint offsetToData = BitConverter.ToUInt32(raw, 4);

				bool isNamed = (name & 0x80000000) != 0;
				if (isNamed)
				{
					// pefile stops at a name that starts inside the previous one.
					ulong begin = baseRva + (name & 0x7FFFFFFF);
					if (haveLastName && lastNameBegin < begin && lastNameEnd >= begin)
					{
						break;
					}
					byte[] length = pe.GetData(begin, 2);
					lastNameBegin = begin;
					lastNameEnd = begin + (length != null && length.Length == 2 ? BitConverter.ToUInt16(length, 0) : 0UL);
					haveLastName = true;
				}

				if ((offsetToData & 0x80000000) != 0)
				{
					ulong target = baseRva + (offsetToData & 0x7FFFFFFF);
					if (dirs.Contains(target))
					{
						break; // a directory that loops back on itself
					}
					List<Entry> sub = ParseDirectory(pe, target, baseRva, level + 1, new List<ulong>(dirs) { target }, ref totalEntries);
					if (sub == null)
					{
						break;
					}
					entries.Add(new Entry { Name = name, IsNamed = isNamed, Directory = sub });
				}
				else
				{
					byte[] data = pe.GetData(baseRva + (offsetToData & 0x7FFFFFFF), 16);
					if (data == null || data.Length < 16)
					{
						break;
					}
					entries.Add(new Entry
					{
						Name = name,
						IsNamed = isNamed,
						DataRva = BitConverter.ToUInt32(data, 0),
						DataSize = BitConverter.ToUInt32(data, 4),
						HasData = true
					});
				}
				rva += 8;
			}
			return entries;
		}

		#endregion

		#region VS_VERSIONINFO

		/// <summary>
		/// The string table Windows reads (FileVersionInfo, the shell, sigcheck): the first
		/// VarFileInfo\Translation entry (040904E4 when there is none), then 040904B0, 040904E4 and
		/// 04090000, taking the first that has a FileVersion other than spaces. Where Windows finds none,
		/// the first translation's table, or else the first table with strings.
		/// </summary>
		private static Dictionary<string, string> PickTable(VersionInfo info, out string tableKey)
		{
			string first = info.Translations.Count > 0 ? info.Translations[0] : "040904E4";
			var keys = new List<string> { first };
			keys.AddRange(FallbackTables.Where(k => !k.Equals(first, StringComparison.OrdinalIgnoreCase)));

			foreach (string key in keys)
			{
				Dictionary<string, string> table = FindTable(info, key, out tableKey);
				string version;
				if (table != null && table.TryGetValue("FileVersion", out version) && !string.IsNullOrWhiteSpace(version))
				{
					return table;
				}
			}

			Dictionary<string, string> translated = FindTable(info, first, out tableKey);
			if (translated != null)
			{
				return translated;
			}
			foreach (KeyValuePair<string, Dictionary<string, string>> table in info.Tables)
			{
				if (table.Value.Count > 0)
				{
					tableKey = table.Key;
					return table.Value;
				}
			}
			tableKey = "";
			return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		}

		private static Dictionary<string, string> FindTable(VersionInfo info, string key, out string tableKey)
		{
			foreach (KeyValuePair<string, Dictionary<string, string>> table in info.Tables)
			{
				if (table.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
				{
					tableKey = table.Key;
					return table.Value;
				}
			}
			tableKey = "";
			return null;
		}

		// VS_VERSIONINFO: blocks of (wLength, wValueLength, wType, UTF-16 key, padding, value, padding,
		// children), all aligned to 4 bytes from the start of the resource.
		private static void ParseVersionTables(byte[] d, VersionInfo info)
		{
			Block root;
			if (!ReadBlock(d, 0, d.Length, out root) || root.Key != "VS_VERSION_INFO")
			{
				return;
			}
			int fixedStart = Align(root.AfterKey);
			if (root.ValueLength >= FixedFileInfoLength && fixedStart + FixedFileInfoLength <= root.End
				&& BitConverter.ToUInt32(d, fixedStart) == FixedFileInfoSignature)
			{
				uint ms = BitConverter.ToUInt32(d, fixedStart + 8);
				uint ls = BitConverter.ToUInt32(d, fixedStart + 12);
				info.FileVersionNumber = string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}.{3}", ms >> 16, ms & 0xFFFF, ls >> 16, ls & 0xFFFF);
			}

			int pos = Align(Align(root.AfterKey) + root.ValueLength);
			Block child;
			while (ReadBlock(d, pos, root.End, out child))
			{
				if (child.Key == "StringFileInfo")
				{
					int tablePos = Align(child.AfterKey);
					Block table;
					while (ReadBlock(d, tablePos, child.End, out table))
					{
						var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
						int stringPos = Align(table.AfterKey);
						Block entry;
						while (ReadBlock(d, stringPos, table.End, out entry))
						{
							int valueStart = Align(entry.AfterKey);
							int valueEnd = Math.Min(entry.End, valueStart + Math.Max(entry.ValueLength, 0) * 2);
							if (entry.ValueLength > 0 && valueEnd > valueStart && !strings.ContainsKey(entry.Key))
							{
								strings.Add(entry.Key, ReadUtf16(d, valueStart, valueEnd));
							}
							stringPos = Align(entry.Start + entry.Length);
						}
						info.Tables.Add(new KeyValuePair<string, Dictionary<string, string>>(table.Key, strings));
						tablePos = Align(table.Start + table.Length);
					}
				}
				else if (child.Key == "VarFileInfo")
				{
					int varPos = Align(child.AfterKey);
					Block var;
					while (ReadBlock(d, varPos, child.End, out var))
					{
						if (var.Key == "Translation")
						{
							int valueStart = Align(var.AfterKey);
							int valueEnd = Math.Min(var.End, valueStart + var.ValueLength);
							for (int p = valueStart; p + 4 <= valueEnd; p += 4)
							{
								info.Translations.Add(string.Format(CultureInfo.InvariantCulture, "{0:X4}{1:X4}",
									BitConverter.ToUInt16(d, p), BitConverter.ToUInt16(d, p + 2)));
							}
						}
						varPos = Align(var.Start + var.Length);
					}
				}
				pos = Align(child.Start + child.Length);
			}
		}

		private struct Block
		{
			public int Start;
			public int Length;
			public int End;
			public int ValueLength;
			public string Key;
			public int AfterKey;
		}

		private static bool ReadBlock(byte[] d, int start, int limit, out Block block)
		{
			block = default(Block);
			if (start < 0 || start + 6 > limit || start + 6 > d.Length)
			{
				return false;
			}
			int length = BitConverter.ToUInt16(d, start);
			if (length < 6)
			{
				return false;
			}
			int valueLength = BitConverter.ToUInt16(d, start + 2);
			int end = Math.Min(Math.Min(start + length, limit), d.Length);
			int keyEnd = start + 6;
			while (keyEnd + 1 < end && (d[keyEnd] != 0 || d[keyEnd + 1] != 0))
			{
				keyEnd += 2;
			}
			string key = Encoding.Unicode.GetString(d, start + 6, keyEnd - (start + 6));
			block = new Block
			{
				Start = start,
				Length = length,
				End = end,
				ValueLength = valueLength,
				Key = key,
				AfterKey = Math.Min(keyEnd + 2, end)
			};
			return true;
		}

		private static string ReadUtf16(byte[] d, int start, int end)
		{
			int stop = start;
			while (stop + 1 < end && (d[stop] != 0 || d[stop + 1] != 0))
			{
				stop += 2;
			}
			return Encoding.Unicode.GetString(d, start, stop - start);
		}

		private static int Align(int offset)
		{
			return (offset + 3) & ~3;
		}

		#endregion
	}
}
