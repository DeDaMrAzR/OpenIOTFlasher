using System;
using System.Collections.Generic;

namespace BK7231Flasher
{
	internal static class SpiNorErasePlan
	{
		internal const int SectorSize = 4096;
		internal const int AddressLimit = 0x1000000;

		internal readonly struct Unit
		{
			internal readonly int Address;
			internal readonly int Size;
			internal readonly byte Opcode;
			internal readonly int TimeoutMs;

			internal Unit(int address, int size, byte opcode, int timeoutMs = 5000)
			{
				Address = address;
				Size = size;
				Opcode = opcode;
				TimeoutMs = timeoutMs;
			}
		}

		readonly struct Parameter
		{
			internal readonly int Id, Major, Minor, Length, Address;

			internal Parameter(byte[] headers, int index)
			{
				int i = index * 8;
				Id = headers[i] | (headers[i + 7] << 8);
				Minor = headers[i + 1];
				Major = headers[i + 2];
				Length = headers[i + 3] * 4;
				Address = headers[i + 4] | (headers[i + 5] << 8) | (headers[i + 6] << 16);
			}

			internal bool IsReadable(int headerCount, int minimumLength)
			{
				return Major == 1 && Length >= minimumLength && (Address & 3) == 0
					&& Address >= 8 + headerCount * 8 && Address <= AddressLimit - Length;
			}
		}

		static List<Unit> Legacy(int start, int end)
		{
			var units = new List<Unit>((end - start) / SectorSize);
			for (int address = start; address < end; address += SectorSize)
				units.Add(new Unit(address, SectorSize, 0x20));
			return units;
		}

		static List<Unit> Reject(string reason, out string error)
		{
			error = reason;
			return null;
		}

		internal static List<Unit> Create(Func<int, int, byte[]> readSfdp, int capacity, int start, int length, out string error)
		{
			error = null;
			if (start < 0 || length <= 0 || start % SectorSize != 0 || length % SectorSize != 0
				|| (long)start + length > Math.Min(capacity, AddressLimit))
				return Reject("Erase range exceeds the flash or is unaligned.", out error);
			int end = start + length;
			byte[] header = readSfdp(0, 8);
			if (header == null || BitConverter.ToUInt32(header, 0) != 0x50444653 || header[5] != 1 || header[7] != 0xFF)
				return Legacy(start, end);

			int count = header[6] + 1;
			byte[] headers = readSfdp(8, count * 8);
			if (headers == null)
				return Legacy(start, end);

			var basic = new Parameter(headers, 0);
			if (basic.Id != 0xFF00)
				return Legacy(start, end);
			Parameter map = default;
			bool hasMap = false;
			for (int i = 1; i < count; i++)
			{
				var parameter = new Parameter(headers, i);
				if (parameter.Id == 0xFF00 && parameter.Major == 1
					&& (parameter.Minor > basic.Minor || (parameter.Minor == basic.Minor && parameter.Length > basic.Length)))
					basic = parameter;
				if (parameter.Id == 0xFF81 && (!hasMap || (parameter.Major == 1
					&& (map.Major != 1 || parameter.Minor > map.Minor))))
				{
					map = parameter;
					hasMap = true;
				}
			}

			if (!basic.IsReadable(count, 36))
				return Legacy(start, end);
			byte[] table = readSfdp(basic.Address, Math.Min(basic.Length, 40));
			if (table == null)
				return Legacy(start, end);

			uint density = BitConverter.ToUInt32(table, 4);
			int exponent = (int)(density & 0x7FFFFFFF);
			long bits = (density & 0x80000000) == 0 ? (long)density + 1
				: exponent >= 3 && exponent < 63 ? 1L << exponent : 0;
			if (bits != (long)capacity * 8)
				return Reject("SFDP density disagrees with the detected flash capacity.", out error);

			int addressBytes = (table[2] >> 1) & 3;
			if (addressBytes > 1)
				return Reject("SFDP does not describe a supported three-byte address mode.", out error);

			bool uniform4K = (table[0] & 3) == 1 && table[1] == 0x20;
			var types = new Unit[4];
			int available = 0;
			uint timings = table.Length >= 40 ? BitConverter.ToUInt32(table, 36) : 0;
			int multiplier = ((int)timings & 15) + 1;
			for (int i = 0; i < types.Length; i++)
			{
				int sizeExponent = table[28 + i * 2];
				byte opcode = table[29 + i * 2];
				// Only recognized three-byte addressed erase commands belong in this path.
				if (opcode == 0x20 && sizeExponent != 0 && sizeExponent != 12)
					return Reject("SFDP reports a nonstandard size for opcode 0x20.", out error);
				if ((opcode == 0x20 && sizeExponent == 12) || (opcode == 0x52 && sizeExponent == 15)
					|| (opcode == 0xD8 && sizeExponent >= 13 && sizeExponent <= 18))
				{
					int timing = (int)(timings >> (4 + 7 * i)) & 127;
					int unitCode = timing >> 5;
					int unitMs = unitCode == 0 ? 1 : unitCode == 1 ? 16 : unitCode == 2 ? 128 : 1000;
					int timeout = Math.Max(5000, 2 * multiplier * ((timing & 31) + 1) * unitMs);
					types[i] = new Unit(0, 1 << sizeExponent, opcode, timeout);
					available |= 1 << i;
				}
			}

			var plan = new List<Unit>();
			if (!hasMap)
			{
				// A conforming SFDP device needs a sector map when its erase types vary by region.
				if (BuildRegion(plan, types, available, 0, capacity, start, end))
					return plan;
				return uniform4K ? Legacy(start, end)
					: Reject("SFDP erase types cannot cover the requested range.", out error);
			}

			byte[] regions = map.IsReadable(count, 8) ? readSfdp(map.Address, map.Length) : null;
			int descriptor = regions == null ? 0 : (int)BitConverter.ToUInt32(regions, 0);
			int regionCount = ((descriptor >> 16) & 255) + 1;
			// Support single static maps. Configurable maps require device-specific probe commands.
			if ((descriptor & 0xFF03) != 3 || regions == null || regions.Length != (regionCount + 1) * 4)
				return uniform4K ? Legacy(start, end)
					: Reject("SFDP sector map cannot be resolved and does not confirm uniform 4 KiB erase.", out error);

			int regionStart = 0;
			for (int i = 0; i < regionCount; i++)
			{
				uint region = BitConverter.ToUInt32(regions, (i + 1) * 4);
				long regionEnd = regionStart + ((long)(region >> 8) + 1) * 256;
				if (regionEnd > capacity)
					return Reject("SFDP sector map exceeds the flash capacity.", out error);
				if (!BuildRegion(plan, types, (int)region & available, regionStart, (int)regionEnd, start, end))
					return Reject("SFDP sector map cannot cover the requested range.", out error);
				regionStart = (int)regionEnd;
			}
			return regionStart == capacity ? plan : Reject("SFDP sector map does not cover the flash capacity.", out error);
		}

		static bool BuildRegion(List<Unit> plan, Unit[] types, int mask, int start, int end, int requestedStart, int requestedEnd)
		{
			end = Math.Min(end, requestedEnd);
			int address = Math.Max(start, requestedStart);
			if (address >= end)
				return true;
			for (int i = 0; i < types.Length; i++)
			for (int j = i + 1; j < types.Length; j++)
				if ((mask & (1 << i)) != 0 && (mask & (1 << j)) != 0
					&& types[i].Opcode == types[j].Opcode && types[i].Size != types[j].Size)
					return false;
			while (address < end)
			{
				Unit best = default;
				for (int i = 0; i < types.Length; i++)
				{
					Unit type = types[i];
					if ((mask & (1 << i)) != 0 && type.Size > best.Size
						&& address % type.Size == 0 && type.Size <= end - address)
						best = type;
				}
				if (best.Size == 0)
					return false;
				plan.Add(new Unit(address, best.Size, best.Opcode, best.TimeoutMs));
				address += best.Size;
			}
			return true;
		}
	}
}
