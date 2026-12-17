using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DllTrace.Core;

public enum PeArch
{
    Unknown = 0,
    X86 = 1,
    X64 = 2,
    ARM64 = 3,
    ARM = 4,
}

/// <summary>单个 PE 文件的静态解析结果。</summary>
public sealed class PeInfo
{
    public PeArch Arch { get; set; } = PeArch.Unknown;
    /// <summary>静态导入表中的 DLL 名称（按导入顺序，未去重）。</summary>
    public List<string> ImportDlls { get; } = new();
    /// <summary>延迟加载导入表中的 DLL 名称。</summary>
    public List<string> DelayImportDlls { get; } = new();
    public string? Error { get; set; }
}

/// <summary>
/// 纯静态 PE 解析器：只读文件，不执行目标程序。
/// 解析 DOS 头 -> PE 头 -> OptionalHeader 数据目录 -> 导入表 / 延迟加载导入表。
/// </summary>
public static class PeParser
{
    private const ushort MachineI386  = 0x014C;
    private const ushort MachineAmd64 = 0x8664;
    private const ushort MachineArm   = 0x01C4;
    private const ushort MachineArm64 = 0xAA64;

    private const ushort OptionalMagicPe32  = 0x10B;
    private const ushort OptionalMagicPe32P = 0x20B;

    private const int ImportDirectoryIndex      = 1;
    private const int DelayLoadDirectoryIndex   = 13;

    public static PeArch MachineToArch(ushort machine) => machine switch
    {
        MachineI386  => PeArch.X86,
        MachineAmd64 => PeArch.X64,
        MachineArm64 => PeArch.ARM64,
        MachineArm   => PeArch.ARM,
        _            => PeArch.Unknown,
    };

    public static string ArchToString(PeArch arch) => arch switch
    {
        PeArch.X86   => "x86 (32 位)",
        PeArch.X64   => "x64 (64 位)",
        PeArch.ARM64 => "ARM64",
        PeArch.ARM   => "ARM",
        _            => "未知",
    };

    /// <summary>解析指定文件的 PE 信息。任何阶段失败都会在 Error 中给出可读原因。</summary>
    public static PeInfo Parse(string filePath)
    {
        var info = new PeInfo();
        try
        {
            // 只读共享打开：不锁文件、不修改原始文件
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var br = new BinaryReader(fs);

            // ---- DOS Header ----
            if (fs.Length < 0x40) { info.Error = "文件过小，不是有效的 PE 文件"; return info; }
            if (br.ReadUInt16() != 0x5A4D) // 'MZ'
            { info.Error = "缺少 MZ 标记，不是 PE 可执行文件"; return info; }

            fs.Seek(0x3C, SeekOrigin.Begin);          // e_lfanew
            long peSigOffset = br.ReadInt32();
            if (peSigOffset <= 0 || peSigOffset + 24 > fs.Length)
            { info.Error = "PE 头偏移非法，文件可能损坏"; return info; }

            fs.Seek(peSigOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550)        // 'PE\0\0'
            { info.Error = "缺少 PE 签名，不是有效的 PE 文件"; return info; }

            // ---- COFF File Header (20 字节) ----
            ushort machine = br.ReadUInt16();
            info.Arch = MachineToArch(machine);
            ushort numberOfSections = br.ReadUInt16();
            br.ReadInt32(); // TimeDateStamp
            br.ReadUInt32(); // PointerToSymbolTable
            br.ReadUInt32(); // NumberOfSymbols
            ushort sizeOfOptionalHeader = br.ReadUInt16();
            br.ReadUInt16(); // Characteristics

            if (sizeOfOptionalHeader == 0 || numberOfSections == 0 || numberOfSections > 96)
            { info.Error = "COFF 头字段非法"; return info; }

            long optionalHeaderOffset = peSigOffset + 4 + 20;

            // ---- OptionalHeader ----
            fs.Seek(optionalHeaderOffset, SeekOrigin.Begin);
            ushort magic = br.ReadUInt16();
            bool pe32Plus;
            switch (magic)
            {
                case OptionalMagicPe32:  pe32Plus = false; break;
                case OptionalMagicPe32P: pe32Plus = true;  break;
                default: info.Error = $"无法识别的 OptionalHeader 魔数 0x{magic:X4}"; return info;
            }

            // NumberOfRvaAndSizes 在 PE32 位于 OptionalHeader 内偏移 92，PE32+ 位于 108
            long numberOfRvaAndSizesOffset = optionalHeaderOffset + (pe32Plus ? 108 : 92);
            fs.Seek(numberOfRvaAndSizesOffset, SeekOrigin.Begin);
            uint numberOfRvaAndSizes = br.ReadUInt32();

            long dataDirOffset = optionalHeaderOffset + (pe32Plus ? 112 : 96);

            (uint rva, uint size) ReadDataDir(int index)
            {
                if (index >= numberOfRvaAndSizes) return (0, 0);
                fs.Seek(dataDirOffset + index * 8L, SeekOrigin.Begin);
                return (br.ReadUInt32(), br.ReadUInt32());
            }

            // ---- Section Table（用于 RVA -> 文件偏移换算）----
            var sections = new List<(uint va, uint vsize, uint rawPtr, uint rawSize)>(numberOfSections);
            long sectionTableOffset = optionalHeaderOffset + sizeOfOptionalHeader;
            fs.Seek(sectionTableOffset, SeekOrigin.Begin);
            for (int i = 0; i < numberOfSections; i++)
            {
                br.ReadBytes(8);          // Name
                uint vsize = br.ReadUInt32();
                uint va = br.ReadUInt32();
                uint rawSize = br.ReadUInt32();
                uint rawPtr = br.ReadUInt32();
                br.ReadBytes(16);         // 其余字段
                sections.Add((va, vsize, rawPtr, rawSize));
            }

            long RvaToOffset(uint rva)
            {
                foreach (var s in sections)
                {
                    if (rva >= s.va && rva < s.va + Math.Max(s.vsize, s.rawSize))
                    {
                        long delta = rva - s.va;
                        if (delta < s.rawSize) return s.rawPtr + delta;
                    }
                }
                // 落在头部区域内时 RVA 与文件偏移近似相等
                return rva;
            }

            string ReadAsciiZ(uint rva, int maxLen = 512)
            {
                if (rva == 0) return string.Empty;
                long off = RvaToOffset(rva);
                if (off < 0 || off >= fs.Length) return string.Empty;
                fs.Seek(off, SeekOrigin.Begin);
                var buf = new List<byte>(maxLen);
                for (int i = 0; i < maxLen; i++)
                {
                    int b = fs.ReadByte();
                    if (b <= 0) break;
                    buf.Add((byte)b);
                }
                return Encoding.ASCII.GetString(buf.ToArray());
            }

            // ---- 导入表（IMAGE_IMPORT_DESCRIPTOR，每个 20 字节，全零项结束）----
            var (importRva, importSize) = ReadDataDir(ImportDirectoryIndex);
            if (importRva != 0)
            {
                long descOffset = RvaToOffset(importRva);
                int maxDescriptors = Math.Max(1, (int)Math.Min(importSize / 20, 4096));
                for (int i = 0; i < maxDescriptors; i++)
                {
                    fs.Seek(descOffset + i * 20L, SeekOrigin.Begin);
                    uint originalFirstThunk = br.ReadUInt32();
                    br.ReadUInt32(); // TimeDateStamp
                    br.ReadUInt32(); // ForwarderChain
                    uint nameRva = br.ReadUInt32();
                    uint firstThunk = br.ReadUInt32();
                    if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0) break;
                    string dllName = ReadAsciiZ(nameRva);
                    if (!string.IsNullOrWhiteSpace(dllName))
                        info.ImportDlls.Add(dllName);
                }
            }

            // ---- 延迟加载导入表（IMAGE_DELAYLOAD_DESCRIPTOR，每个 32 字节，全零项结束）----
            var (delayRva, delaySize) = ReadDataDir(DelayLoadDirectoryIndex);
            if (delayRva != 0)
            {
                long descOffset = RvaToOffset(delayRva);
                int maxDescriptors = Math.Max(1, (int)Math.Min(delaySize / 32, 4096));
                for (int i = 0; i < maxDescriptors; i++)
                {
                    fs.Seek(descOffset + i * 32L, SeekOrigin.Begin);
                    uint attrs = br.ReadUInt32();
                    uint dllNameRva = br.ReadUInt32();
                    if (attrs == 0 && dllNameRva == 0) break;
                    // 其余字段不用
                    string dllName = ReadAsciiZ(dllNameRva);
                    if (!string.IsNullOrWhiteSpace(dllName))
                        info.DelayImportDlls.Add(dllName);
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            info.Error = "读取被拒绝：权限不足";
        }
        catch (IOException ex)
        {
            info.Error = "读取失败：" + ex.Message;
        }
        catch (Exception ex)
        {
            info.Error = "解析异常：" + ex.Message;
        }
        return info;
    }
}
