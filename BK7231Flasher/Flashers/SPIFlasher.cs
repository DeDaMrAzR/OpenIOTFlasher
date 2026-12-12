using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;

namespace BK7231Flasher
{
	public class SPIFlasher : BaseFlasher
	{
		protected CH341DEV hd;
		private bool ch341Opened;
		bool readFailed;



		public byte[] ReadJEDECID()
		{
			byte[] cmd = new byte[4] { 0x9F, 0x00, 0x00, 0x00 };
			byte[] resp = hd.Ch341SPI4Stream(cmd);
			return resp;
		}

		public int GetFlashSize(byte[] jedec)
		{
			if (jedec == null || jedec.Length < 4)
				return 0;
			long size = SPIFlashInfoList.Singleton.GetFlashSize(GetFlashMIDFromJEDEC(jedec));
			return size > 0 && size < 64 * 1024 * 1024 ? (int)size : 0;
		}

		int GetFlashMIDFromJEDEC(byte[] jedec)
		{
			if (jedec == null || jedec.Length < 4)
				return 0;
			return jedec[1] | (jedec[2] << 8) | (jedec[3] << 16);
		}
		
		public bool CheckFlashEmpty(uint address, int size)
		{
			byte[] d = ReadFlash(address, size , true);
			if (d == null)
				return false;
			for (int i = 0; i < size; i++)
			{
				if (d[i] != 0xff)
					return false;
			}
			return true;
		}
		public bool CheckFlash(uint address, int size, byte[] data) {
			byte[] d = ReadFlash(address, size);
			for(int i = 0; i < data.Length; i++)
			{
				if (d[i] != data[i])
					return false;
			}
			return true;
		}
		const int LegacyReadSize = 256;
		const int LargerReadSize = 2048;
		bool? largerReadSupported;

		byte[] ReadTransaction(uint address, byte[] command)
		{
			command[0] = 0x03;
			command[1] = (byte)(address >> 16);
			command[2] = (byte)(address >> 8);
			command[3] = (byte)address;
			return hd?.Ch341SPI4Stream(command);
		}

		bool MatchesLegacyReads(uint address, byte[] largeResponse, byte[] legacyCommand)
		{
			for (int offset = 0; offset < LargerReadSize; offset += LegacyReadSize)
			{
				byte[] expected = ReadTransaction(address + (uint)offset, legacyCommand);
				if (expected == null)
					return false;
				for (int i = 0; i < LegacyReadSize; i++)
					if (expected[4 + i] != largeResponse[4 + offset + i])
						return false;
			}
			return true;
		}

		public byte[] ReadFlash(uint address, int size, bool bSilent = false)
		{
			if (!isValidFlashRange(address, size))
			{
				addErrorLine("SPI read range is outside the flash/address bounds.");
				return null;
			}
			byte[] result = new byte[size];
			byte[] legacyCommand = new byte[4 + LegacyReadSize];
			byte[] largeCommand = size >= LargerReadSize && largerReadSupported != false
				? new byte[4 + LargerReadSize] : null;
			if (largeCommand != null && !largerReadSupported.HasValue)
				for (int i = 4; i < largeCommand.Length; i++)
					largeCommand[i] = 0xA5;
			int lastPercent = -1;
			if (!bSilent)
			{
				addLogLine($"Read range: 0x{address:X6}-0x{address + size - 1:X6} ({size} bytes).");
				logger.setProgress(0, size);
				logger.setState("Reading", Color.White);
			}
			for (int offset = 0; offset < size;)
			{
				if (isCancelled || cancellationToken.IsCancellationRequested)
					return null;
				uint addr = address + (uint)offset;
				int remaining = size - offset;
				int readSize = Math.Min(LegacyReadSize, remaining);
				byte[] response = null;
				if (largeCommand != null && largerReadSupported != false && remaining >= LargerReadSize)
				{
					response = ReadTransaction(addr, largeCommand);
					largerReadSupported = response != null
						&& (largerReadSupported == true || MatchesLegacyReads(addr, response, legacyCommand));
					if (largerReadSupported == true)
						readSize = LargerReadSize;
					else
						response = null;
				}
				response = response ?? ReadTransaction(addr, legacyCommand);
				if (response == null)
				{
					if (!bSilent)
						addErrorLine($"Failed to read SPI flash at 0x{addr:X6}.");
					return null;
				}
				Array.Copy(response, 4, result, offset, readSize);
				offset += readSize;
				if (!bSilent)
				{
					int percent = (int)((long)offset * 100 / size);
					if (percent != lastPercent)
					{
						SetOperationProgress($"Reading: ({percent,3}%) 0x{address + offset:X6}", Color.Black);
						lastPercent = percent;
					}
					logger.setProgress(offset, size);
				}
			}

			if (!bSilent)
				FinishOperationProgress();
			return result;
		}
		public byte ReadStatus()
		{
			return ReadStatusRegister(0x05);
		}

		public byte ReadStatusRegister(byte opcode)
		{
			byte[] cmd = new byte[2] { opcode, 0x00 }; // Read Status Register
			byte[] resp = hd?.Ch341SPI4Stream(cmd);
			return resp != null ? resp[1] : (byte)0xFF;
		}

		public bool WaitWriteComplete(int timeoutMs = 5000)
		{
			int elapsed = 0;
			const int pollInterval = 1; // ms
			while (elapsed < timeoutMs)
			{
				if ((ReadStatus() & 0x01) == 0)
					return true; // WIP=0
				Thread.Sleep(pollInterval);
				elapsed += pollInterval;
			}
			addLogLine("Error: Flash write timed out.");
			return false;
		}

		public bool WriteEnable()
		{
			byte[] cmd = new byte[1] { 0x06 }; // Write Enable
			hd.Ch341SPI4Stream(cmd);
			return (ReadStatus() & 0x02) != 0; // WEL=1
		}

		public bool WriteStatusRegister(byte opcode, byte value)
		{
			// Enable writes
			if (!WriteEnable())
				return false;

			byte[] cmd = new byte[2] { opcode, value };
			hd.Ch341SPI4Stream(cmd);

			return WaitWriteComplete(5000);
		}

		public bool WriteStatusRegisters(byte status1, byte status2)
		{
			// Enable writes
			if (!WriteEnable())
				return false;

			byte[] cmd = new byte[3] { 0x01, status1, status2 };
			hd.Ch341SPI4Stream(cmd);

			return WaitWriteComplete(5000);
		}

		byte[] ReadSfdp(int address, int length)
		{
			byte[] command = new byte[5 + length];
			command[0] = 0x5A;
			command[1] = (byte)(address >> 16);
			command[2] = (byte)(address >> 8);
			command[3] = (byte)address;
			byte[] first = hd?.Ch341SPI4Stream(command);
			if (first == null)
				return null;

			// CH341 reports success without a byte count. Different fill bytes
			// expose untouched bytes in an incomplete response.
			for (int i = 5; i < command.Length; i++)
				command[i] = 0xFF;
			byte[] second = hd?.Ch341SPI4Stream(command);
			if (second == null)
				return null;
			byte[] result = new byte[length];
			for (int i = 0; i < length; i++)
			{
				if (first[5 + i] != second[5 + i])
					return null;
				result[i] = first[5 + i];
			}
			return result;
		}

		List<SpiNorErasePlan.Unit> PlanErase(uint offset, int length)
		{
			const int sectorSize = SpiNorErasePlan.SectorSize;
			long roundedLength = ((long)length + sectorSize - 1) / sectorSize * sectorSize;
			if (length <= 0 || offset % sectorSize != 0 || !isValidFlashRange(offset, roundedLength))
			{
				addErrorLine("SPI erase range is unaligned or outside the flash/address bounds.");
				return null;
			}
			if (isCancelled || cancellationToken.IsCancellationRequested)
				return null;

			var plan = SpiNorErasePlan.Create(ReadSfdp, flashSize, (int)offset, (int)roundedLength, out string error);
			if (isCancelled || cancellationToken.IsCancellationRequested)
				return null;
			if (plan == null)
				addErrorLine(error);
			else if (plan.Exists(unit => unit.Opcode != 0x20)
				&& GetFlashMIDFromJEDEC(hd?.Ch341SPI4Stream(new byte[] { 0x9F, 0xFF, 0xFF, 0xFF })) != flashJedecId)
			{
				addErrorLine("JEDEC ID changed while planning the SPI erase.");
				return null;
			}
			return plan;
		}

		int ReadEraseStatus()
		{
			byte[] response = hd?.Ch341SPI4Stream(new byte[] { 0x05, 0 });
			return response == null || response[1] == 0xFF ? -1 : response[1];
		}

		bool WaitForEraseStatus(int expected, int timeoutMs)
		{
			var elapsed = Stopwatch.StartNew();
			do
			{
				if (isCancelled || cancellationToken.IsCancellationRequested)
					return false;
				int status = ReadEraseStatus();
				if (status >= 0 && (status & 3) == expected)
					return true;
				Thread.Sleep(1);
			} while (elapsed.ElapsedMilliseconds < timeoutMs);
			return false;
		}

		bool EraseUnit(SpiNorErasePlan.Unit unit, out string error)
		{
			error = "write enable failed";
			if (hd?.Ch341SPI4Stream(new byte[] { 0x06 }) == null || !WaitForEraseStatus(2, 100))
				return false;
			if (isCancelled || cancellationToken.IsCancellationRequested)
				return false;
			int address = unit.Address;
			byte[] command = { unit.Opcode, (byte)(address >> 16), (byte)(address >> 8), (byte)address };
			error = "erase command transfer failed";
			if (hd?.Ch341SPI4Stream(command) == null)
				return false;

			error = "erase completion could not be confirmed";
			// A missed status read does not require resending the erase command.
			return WaitForEraseStatus(0, unit.TimeoutMs);
		}

		bool ExecuteErasePlan(List<SpiNorErasePlan.Unit> plan)
		{
			var counts = new SortedDictionary<int, int>();
			int total = 0;
			foreach (var unit in plan)
			{
				counts.TryGetValue(unit.Size, out int count);
				counts[unit.Size] = count + 1;
				total += unit.Size;
			}
			foreach (var item in counts)
				addLogLine($"SPI erase plan: {item.Value} x {item.Key / 1024} KiB.");

			logger.setState("Erasing", Color.White);
			logger.setProgress(0, total);
			int done = 0;
			foreach (var unit in plan)
			{
				if (isCancelled || cancellationToken.IsCancellationRequested)
					return false;
				if (!EraseUnit(unit, out string error))
				{
					addErrorLine($"SPI erase at 0x{unit.Address:X6} (opcode 0x{unit.Opcode:X2}): {error}.");
					return false;
				}
				if (!CheckFlashEmpty((uint)unit.Address, unit.Size))
				{
					addErrorLine($"SPI erase blank check failed for the range starting at 0x{unit.Address:X6}.");
					return false;
				}
				done += unit.Size;
				logger.setProgress(done, total);
			}
			logger.setState("Erase done", Color.DarkGreen);
			return true;
		}

		public bool ChipErase()
		{
			return EraseFlash(0, flashSize);
		}

		bool isValidFlashRange(uint address, long length)
		{
			return length > 0 && flashSize > 0
				&& (ulong)address + (ulong)length <= (ulong)flashSize
				&& (ulong)address + (ulong)length <= 0x1000000UL;
		}
		public bool EraseFlash(uint ofs, int len)
		{
			var plan = PlanErase(ofs, len);
			return plan != null && ExecuteErasePlan(plan);
		}

		public bool WriteFlash(uint ofs, int len, byte[] buffer)
		{
			if (buffer == null || len > buffer.Length || !isValidFlashRange(ofs, len))
			{
				addErrorLine("SPI write buffer or range is invalid.");
				return false;
			}
			const int pageSize = 256;
			addLogLine($"Write range: 0x{ofs:X6}-0x{ofs + len - 1:X6} ({len} bytes).");
			int lastPercent = -1;

			logger.setProgress(0, len);
			logger.setState("Writing", Color.White);
			int loops = 0;
			for (int offset = 0; offset < len;)
			{
				logger.setProgress(offset, len);
				if (!WriteEnable())
				{
					FinishOperationProgress();
					return false;
				}

				uint addr = ofs + (uint)offset;
				int pageRemaining = pageSize - (int)(addr % pageSize);
				int writeSize = Math.Min(pageRemaining, len - offset);
				byte[] cmd = new byte[4 + writeSize];
				cmd[0] = 0x02; // Page Program
				cmd[1] = (byte)((addr >> 16) & 0xFF);
				cmd[2] = (byte)((addr >> 8) & 0xFF);
				cmd[3] = (byte)(addr & 0xFF);
				Array.Copy(buffer, offset, cmd, 4, writeSize);

				hd.Ch341SPI4Stream(cmd);
				if (!WaitWriteComplete(5000))
				{
					FinishOperationProgress();
					return false;
				}
				if (loops % 50 == 0)
				{
					byte[] readBack = ReadFlash(addr, writeSize, true);
					if (readBack == null)
					{
						logger.setState("Writing error", Color.Red);
						FinishOperationProgress();
						return false;
					}
					for (int i = 0; i < writeSize; i++)
					{
						if (readBack[i] != buffer[offset + i])
						{
							logger.setState("Writing error", Color.Red);
							FinishOperationProgress();
							return false;
						}
					}
				}
				loops++;
				offset += writeSize;
				logger.setProgress(offset, len);
				int percent = (int)((long)offset * 100 / len);
				if (percent != lastPercent)
				{
					SetOperationProgress($"Writing: ({percent,3}%) 0x{ofs + offset:X6}", Color.Black);
					lastPercent = percent;
				}

			}
			FinishOperationProgress();
			logger.setState("Writing done", Color.DarkGreen);
			return true;
		}

		public bool WriteFlashAndVerify(uint ofs, int len, byte[] buffer)
		{
			if (!WriteFlash(ofs, len, buffer)) return false;

			addLogLine("Verification: full readback comparison.");
			byte[] readBack = ReadFlash(ofs, len, true);
			if (readBack == null) return false;

			for (int i = 0; i < len; i++)
				if (readBack[i] != buffer[i])
					return false;

			addSuccess("Full readback verification passed." + Environment.NewLine);
			return true;
		}

		public byte[] RandomPattern(int len)
		{
			byte[] pattern = new byte[len];
			Random rnd = new Random((int)DateTime.Now.Ticks);
			rnd.NextBytes(pattern);
			return pattern;
		}

		public bool TestReadWrite(uint ofs, int len)
		{
			byte[] pattern = RandomPattern(len);

			//ChipErase();
			addLogLine("Erasing flash...");
			if (!EraseFlash(ofs, len))
				return false;
			byte[] cleared = ReadFlash(ofs, len);
			for (int i = 0; i < len; i++)
			{
				if (cleared[i] != 0xff)
				{
					addLogLine("Clear error");
					return false;
				}
			}

			addLogLine("Writing pattern...");
			if (!WriteFlashAndVerify(ofs, len, pattern))
			{
				addLogLine("Test Failed!");
				return false;
			}

			addLogLine("Test passed!");
			return true;
		}
		public override void doDetect()
		{
			RunDetection(doGenericSetup);
		}
		public virtual bool Sync()
		{
			 return true;
		}
		bool doGenericSetup()
		{
			addLogLine("Connecting: CH341 SPI, " + chipType + ".");

			closePort();
			largerReadSupported = null;
			hd = new CH341DEV(0);
			if (hd.Ch341Open() == -1)
			{
				addError("CH341 error " + hd.getLastError() + Environment.NewLine);
				hd = null;
				return false;
			}
			ch341Opened = true;
			addLog(CH341DEV.GetDllDiagnostics() + Environment.NewLine);
			if (hd.Ch341SetI2CSpeed(3) < 0)
			{
				addError("CH341 setup error " + hd.getLastError() + Environment.NewLine);
				closePort();
				return false;
			}
			addLog("CH341 ready!" + Environment.NewLine);

			if (this.Sync() == false)
			{
				addErrorLine("CH341 sync failed.");
				closePort();
				return false;
			}
			if (this.getAndPrintInfo())
			{
				addErrorLine("Initial get info failed.");
				addErrorLine("This may happen if you don't reset between flash operations");
				addErrorLine("So, make sure that BOOT is connected, do reset (or power off/on) and try again");
				closePort();
				return false;
			}
			return true;
		}
		int flashSize;
		int flashJedecId;
		bool getAndPrintInfo()
		{
			byte[] jedec = this.ReadJEDECID();
			if(jedec == null)
			{
				addErrorLine("Failed to read JEDEC ID!");
				return true;
			}
			flashSize = this.GetFlashSize(jedec);
			if(flashSize <= 0 || flashSize >= 64 * 1024 * 1024)
			{
				addErrorLine("Failed to extract flash size!");
				return true;
			}
			flashJedecId = GetFlashMIDFromJEDEC(jedec);
			int deviceMID = flashJedecId;
			SPIFlashInfo flashInfo = SPIFlashInfoList.Singleton.findFlashForMID(deviceMID);
			if(flashInfo != null)
			{
				addSuccess(FormatFlashInfo(deviceMID, flashInfo.manufacturer, flashSize, flashInfo.icName) + Environment.NewLine);
				if(flashInfo.szMem != flashSize)
				{
					addWarningLine("JEDEC flash size differs from flash list size: JEDEC="
						+ flashSize.ToString("X2") + ", list=" + flashInfo.szMem.ToString("X2"));
				}
			}
			else
			{
				addWarningLine("No flash definition found for MID " + deviceMID.ToString("X8") + ".");
			}
		  
			return false;
		}
		public bool loadAndRunPreprocessedImage(string fname)
		{
			if (File.Exists(fname) == false)
			{
				addErrorLine("File " + fname + " not found!");
				return false;
			}
			byte[] loaderBinary = File.ReadAllBytes(fname);

			return false;
		}
		public bool doWrite(int startSector, int numSectors, byte[] data, WriteMode mode)
		{
			if (doGenericSetup() == false)
			{
				return true;
			}
			//if(upload_ram_loader("loaders/LN882H_RAM_BIN.bin"))
			//{
			//    return true;
			//}
			//flash_program(data,0,data.Length, "", false);
			return false;
		}



		public override void doRead(int startSector = 0x000, int sectors = 10, bool fullRead = false)
		{
			readFailed = true;
			ms?.Dispose();
			ms = null;
			if (doGenericSetup() == false)
			{
				return;
			}
			if(fullRead)
			{
				doReadInternal(0, flashSize);
			}
			else
			{
				// In CH341 SPI modes this inherited parameter is a byte offset.
				doReadInternal((uint)startSector, sectors * 4096);
			}
			ChipReset();
		}
		public virtual bool ChipReset()
		{
			return false;
		}

		bool openPort()
		{
			return false;
		}

		bool VerifyFinalReadback(uint address, byte[] expected, string operation)
		{
			if (!finalReadbackVerification.HasValue)
				return true;
			if (!finalReadbackVerification.Value)
			{
				addLogLine(operation + " final readback skipped.");
				return true;
			}
			try
			{
				if (expected == null || expected.Length == 0 || flashSize <= 0
					|| (ulong)address + (ulong)expected.Length > (ulong)flashSize
					|| (ulong)address + (ulong)expected.Length > 0x1000000UL)
					throw new IOException("Final readback range is outside the SPI flash/address bounds.");
				addLogLine(operation + " final readback...");
				for (int offset = 0; offset < expected.Length; offset += 4096)
				{
					cancellationToken.ThrowIfCancellationRequested();
					if (isCancelled)
						throw new OperationCanceledException();
					int length = Math.Min(4096, expected.Length - offset);
					byte[] actual = ReadFlash(address + (uint)offset, length, true);
					if (actual == null || actual.Length != length)
						throw new IOException("Final SPI readback failed or returned an unexpected length.");
					for (int index = 0; index < length; index++)
						if (actual[index] != expected[offset + index])
							throw new IOException("Final SPI readback differs at 0x" + (address + (uint)(offset + index)).ToString("X") + ".");
					logger.setProgress(offset + length, expected.Length);
				}
				cancellationToken.ThrowIfCancellationRequested();
				if (isCancelled)
					throw new OperationCanceledException();
				addSuccess(operation + " final readback passed." + Environment.NewLine);
				return true;
			}
			catch (Exception exception)
			{
				addErrorLine(operation + " final readback failed: " + exception.Message);
				return false;
			}
		}

		public bool doReadInternal(uint addr, int len)
		{
			readFailed = true;
			ms?.Dispose();
			ms = null;
			byte[] res = ReadFlash(addr, len);
			if (res != null && VerifyFinalReadback(addr, res, "Backup"))
			{
				ms = new MemoryStream(res);
				readFailed = false;
			}
			else
			{
				ms = null;
			}
			return false;
		}
		MemoryStream ms;

		public SPIFlasher(CancellationToken ct) : base(ct)
		{
		}

		public override byte[] getReadResult()
		{
			if (readFailed || ms == null)
				return null;
			return ms.ToArray();
		}
		public override bool doErase(int startSector, int sectors, bool bAll)
		{
			if (!bAll || !doGenericSetup())
				return false;
			var plan = PlanErase(0, flashSize);
			return plan != null && UnprotectFlash() && ExecuteErasePlan(plan);
		}
		public bool UnprotectFlash()
		{
			// Read out status registers before changing protection bits.
			byte sr1Before = ReadStatusRegister(0x05);
			byte sr2Before = ReadStatusRegister(0x35);
			byte sr3Before = ReadStatusRegister(0x15);
			addLogLine("Status before unprotect: SR1=0x" + sr1Before.ToString("X2")
				+ ", SR2(35h)=0x" + sr2Before.ToString("X2")
				+ ", SR3(15h)=0x" + sr3Before.ToString("X2"));

			// Write 0x00 to Status Register 1 (clear BP bits and common TB/SEC/SRP bits)
			if (!WriteStatusRegister(0x01, 0x00))
				return false;

			byte sr1After = ReadStatusRegister(0x05);
			byte sr2After = ReadStatusRegister(0x35);

			if ((sr2After & 0x40) != 0)
			{
				if (sr2After == 0xFF)
				{
					addWarningLine("SR2 read as 0xFF; leaving SR2 bit 6 untouched because the SR2 opcode may be unsupported.");
				}
				else
				{
					// Clear SR2 CMP/TB only, preserving other bits such as QE.
					byte newSr2 = (byte)(sr2After & ~0x40);
					addLogLine("SR2 bit 6 (CMP/TB) is set; clearing it while preserving other SR2 bits.");
					if (!WriteStatusRegister(0x31, newSr2))
						return false;

					sr2After = ReadStatusRegister(0x35);
					if ((sr2After & 0x40) != 0)
					{
						addWarningLine("SR2 bit 6 remained set after WRSR2(31h); trying two-byte WRSR(01h SR1 SR2).");
						if (!WriteStatusRegisters(sr1After, newSr2))
							return false;
						sr2After = ReadStatusRegister(0x35);
					}
				}
			}

			// Verify unprotected: check status register has BP=0 and SR2 CMP/TB is clear.
			sr1After = ReadStatusRegister(0x05);
			sr2After = ReadStatusRegister(0x35);
			addLogLine("Unprotect done, SR1=0x" + sr1After.ToString("X2")
				+ ", SR2(35h)=0x" + sr2After.ToString("X2"));

			return (sr1After & 0x1C) == 0 && (sr2After == 0xFF || (sr2After & 0x40) == 0); // BP0..BP3 and SR2 CMP/TB
		}
		public override void closePort()
		{
			if (hd != null)
			{
				if (ch341Opened)
					hd.Ch341Close();
				hd = null;
				ch341Opened = false;
			}
		}
		public override void Dispose()
		{
			closePort();
			base.Dispose();
		}
		public override void doTestReadWrite(int startSector = 0x000, int sectors = 10)
		{
		}

		public override void doReadAndWrite(int startSector, int sectors, string sourceFileName, WriteMode rwMode)
		{
			if (doGenericSetup() == false)
			{
				return;
			}
			if(string.IsNullOrEmpty(sourceFileName))
			{
				addLogLine("No filename given!");
				return;
			}
			addLogLine("Reading " + sourceFileName + "...");
			byte[] x = File.ReadAllBytes(sourceFileName);
			if (x.Length == 0)
			{
				addErrorLine("Source file is empty.");
				return;
			}
			// In CH341 SPI modes this inherited parameter is a byte offset.
			uint writeOffset = (uint)startSector;
			int eraseLen = x.Length;
			if(bCustomWriteMode)
			{
				long requestedLen = (long)sectors * BK7231Flasher.SECTOR_SIZE;
				if(requestedLen <= 0 || requestedLen > int.MaxValue || x.Length > requestedLen)
				{
					addErrorLine("Custom write length is invalid or smaller than the source file.");
					return;
				}
				eraseLen = (int)requestedLen;
			}
			var erasePlan = PlanErase(writeOffset, eraseLen);
			if (erasePlan == null)
				return;
			if (rwMode == WriteMode.ReadAndWrite)
			{
				if (!isValidFlashRange(0, flashSize))
				{
					addErrorLine("Full SPI backup exceeds the supported address range.");
					return;
				}
				try
				{
					doReadInternal(0, flashSize);
					if (ms == null || ms.Length != flashSize)
					{
						addErrorLine("Full SPI backup failed or was incomplete; flash was not modified.");
						return;
					}
					if (!saveReadResult(0))
					{
						addErrorLine("SPI backup could not be saved; flash was not modified.");
						return;
					}
				}
				catch (Exception ex)
				{
					addErrorLine("SPI backup failed: " + ex.Message);
					return;
				}
			}
			if (isCancelled || cancellationToken.IsCancellationRequested || !UnprotectFlash())
				return;
			addLogLine("Starting SPI write at offset 0x" + writeOffset.ToString("X")
				+ ", erase length 0x" + eraseLen.ToString("X") + ".");
			if (!ExecuteErasePlan(erasePlan))
				return;
			if (isCancelled || cancellationToken.IsCancellationRequested)
				return;
			if(WriteFlash(writeOffset, x.Length,x) == false)
			{
				addErrorLine("SPI write failed.");
				return;
			}
			if (!VerifyFinalReadback(writeOffset, x, "Write"))
				return;
			ChipReset();
			addSuccess("Write complete." + Environment.NewLine);
		}
		bool saveReadResult(string fileName)
		{
			if (readFailed)
				return false;
			if (ms == null)
			{
				addError("There was no result to save." + Environment.NewLine);
				return false;
			}
			byte[] dat = ms.ToArray();
			string fullPath = "backups/" + fileName;
			File.WriteAllBytes(fullPath, dat);
			addLogLine("Saved: " + dat.Length + " bytes to " + fullPath + ".");
			logger.onReadResultQIOSaved(dat, "", fullPath);
			addSuccess("Read complete." + Environment.NewLine);
			return true;
		}
		public override bool saveReadResult(int startOffset)
		{
			string fileName = MiscUtils.formatDateNowFileName("readResult_" + chipType, backupName, "bin");
			return saveReadResult(fileName);
		}
	}
}

