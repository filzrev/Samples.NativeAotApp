using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;

namespace Samples.NativeAotApp;

internal static class Program
{
    private static int Main()
    {
        string cpuName = GetCpuName() ?? "Unknown";
        Console.WriteLine($"CPU: {cpuName}");
        Console.WriteLine($"LSE: {GetLseSupportText()}");
        switch (RuntimeInformation.ProcessArchitecture)
        {
            case Architecture.X64:
                Console.WriteLine($"AvxVnni.IsSupported: {AvxVnni.IsSupported}");
                break;
            case Architecture.Arm64:
                ReportArm64Features();
                break;
        }

        return 0;
    }

    private static void ReportArm64Features()
    {
#if NET11_0_OR_GREATER
#pragma warning disable SYSLIB5003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
        Console.WriteLine($"SVE: {Sve.IsSupported}");
        Console.WriteLine($"SVE2: {Sve2.IsSupported}");
#if NET12_0_OR_GREATER
        Console.WriteLine($"SveAes: {SveAes.IsSupported}");
#else
        Console.WriteLine($"SveAes: {GetSveAesSupportText()}");
#endif
        Console.WriteLine($"SveSha3: {SveSha3.IsSupported}");
        Console.WriteLine($"SveSm4: {SveSm4.IsSupported}");
#pragma warning restore SYSLIB5003 // Type is for evaluation purposes only and is subject to change or removal in future updates. Suppress this diagnostic to proceed.
#endif
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            ReportCpuFeaturesOnWindowsArm64();
    }

#if NET11_0_OR_GREATER && !NET12_0_OR_GREATER
    // System.Runtime.Intrinsics.Arm.SveAes is not present in .NET 11 (added on dotnet/runtime main after the .NET 11 GA branch),
    // so probe the type reflectively; on .NET 12 or later the direct SveAes.IsSupported check in Main is used instead.
    private static string GetSveAesSupportText()
    {
        Type? sveAesType = typeof(AdvSimd).Assembly.GetType("System.Runtime.Intrinsics.Arm.SveAes");
        return sveAesType?.GetProperty("IsSupported")?.GetValue(null) is bool isSupported
            ? isSupported.ToString()
            : "Not available in this runtime";
    }

#endif

    private static readonly (uint Feature, string Name)[] WindowsArm64CpuFeatures =
    [
        (19, "PF_ARM_NEON_INSTRUCTIONS_AVAILABLE"),
        (29, "PF_ARM_V8_INSTRUCTIONS_AVAILABLE"),
        (30, "PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE"),
        (31, "PF_ARM_V8_CRC32_INSTRUCTIONS_AVAILABLE"),
        (34, "PF_ARM_V81_ATOMIC_INSTRUCTIONS_AVAILABLE"),
        (43, "PF_ARM_V82_DP_INSTRUCTIONS_AVAILABLE"),
        (45, "PF_ARM_V83_LRCPC_INSTRUCTIONS_AVAILABLE"),
        (46, "PF_ARM_SVE_INSTRUCTIONS_AVAILABLE"),
        (47, "PF_ARM_SVE2_INSTRUCTIONS_AVAILABLE"),
        (49, "PF_ARM_SVE_AES_INSTRUCTIONS_AVAILABLE"),
        (50, "PF_ARM_SVE_PMULL128_INSTRUCTIONS_AVAILABLE"),
        (55, "PF_ARM_SVE_SHA3_INSTRUCTIONS_AVAILABLE"),
        (56, "PF_ARM_SVE_SM4_INSTRUCTIONS_AVAILABLE"),
        (64, "PF_ARM_SHA3_INSTRUCTIONS_AVAILABLE"),
        (65, "PF_ARM_SHA512_INSTRUCTIONS_AVAILABLE"),
        (67, "PF_ARM_V82_FP16_INSTRUCTIONS_AVAILABLE"),
    ];

    private static void ReportCpuFeaturesOnWindowsArm64()
    {
        foreach (var (feature, name) in WindowsArm64CpuFeatures)
        {
            Console.WriteLine($"{name}: {NativeMethods.IsProcessorFeaturePresent(feature)}");
        }
    }

    // PF_ARM_V81_ATOMIC_INSTRUCTIONS_AVAILABLE (see winnt.h); indicates ARMv8.1 LSE atomics.
    private const uint PfArmV81AtomicInstructionsAvailable = 34;

    private static string GetLseSupportText()
    {
        // LSE (ARMv8.1 Large System Extension) is only meaningful on ARM64 processors.
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
        {
            return "Not applicable (ARM64 only)";
        }

        bool? supported = IsLseSupported();
        return supported switch
        {
            true => "Supported",
            false => "Not supported",
            null => "Unknown",
        };
    }

    private static bool? IsLseSupported()
    {
        if (OperatingSystem.IsWindows())
        {
            return IsLseSupportedWindows();
        }

        if (OperatingSystem.IsLinux())
        {
            return IsLseSupportedLinux();
        }

        if (OperatingSystem.IsMacOS())
        {
            return IsLseSupportedMacOS();
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsLseSupportedWindows()
    {
        return NativeMethods.IsProcessorFeaturePresent(PfArmV81AtomicInstructionsAvailable);
    }

    private static bool? IsLseSupportedLinux()
    {
        // /proc/cpuinfo lists "atomics" in the Features line on LSE-capable kernels.
        if (!TryFindCpuInfoValue(
                static (name, _) => name.Equals("Features", StringComparison.OrdinalIgnoreCase),
                out string features))
        {
            return null;
        }

        return features
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains("atomics", StringComparer.Ordinal);
    }

    private static bool TryFindCpuInfoValue(Func<string, string, bool> matches, out string value)
    {
        value = string.Empty;
        try
        {
            foreach (string line in File.ReadLines("/proc/cpuinfo"))
            {
                int colonIndex = line.IndexOf(':');
                if (colonIndex <= 0)
                {
                    continue;
                }

                string name = line[..colonIndex].Trim();
                string entryValue = line[(colonIndex + 1)..];
                if (matches(name, entryValue))
                {
                    value = entryValue;
                    return true;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Environments without a readable /proc/cpuinfo fall back to "Unknown".
        }

        return false;
    }

    [SupportedOSPlatform("macos")]
    private static bool? IsLseSupportedMacOS()
    {
        // Apple silicon exposes "hw.optional.arm.FEAT_LSE" as a 64-bit sysctl.
        try
        {
            const string name = "hw.optional.arm.FEAT_LSE";
            nuint length = 0;

            if (sysctlbyname(name, IntPtr.Zero, ref length, IntPtr.Zero, 0) != 0 || length == 0)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (sysctlbyname(name, buffer, ref length, IntPtr.Zero, 0) != 0)
                {
                    return null;
                }

                return Marshal.ReadInt64(buffer) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? GetCpuName()
    {
        if (OperatingSystem.IsWindows())
        {
            return GetCpuNameWindows();
        }

        if (OperatingSystem.IsLinux())
        {
            return GetCpuNameLinux();
        }

        if (OperatingSystem.IsMacOS())
        {
            return GetCpuNameMacOS();
        }

        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? GetCpuNameWindows()
    {
        try
        {
            // HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0\ProcessorNameString
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0", writable: false);
            return (key?.GetValue("ProcessorNameString") as string)?.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // x86/x64: "model name" (case-insensitive)
    // ARM: "ModelName" / "Processor" / "Model" (ordinal, so x86's "processor: 0" does not match)
    private static bool IsCpuNameField(string name)
    {
        return name.Equals("model name", StringComparison.OrdinalIgnoreCase)
            || name.Equals("ModelName", StringComparison.Ordinal)
            || name.Equals("Processor", StringComparison.Ordinal)
            || name.Equals("Model", StringComparison.Ordinal);
    }

    private static string? GetCpuNameLinux()
    {
        if (TryFindCpuInfoValue(
                static (name, value) => IsCpuNameField(name) && value.Trim().Length > 0,
                out string value))
        {
            return value.Trim();
        }

        // ARM64 Linux with a device tree (e.g. Raspberry Pi): read the "model" property.
        return ReadDeviceTreeModel();
    }

    private static string? ReadDeviceTreeModel()
    {
        // /proc/device-tree/model is usually a symlink to the first path.
        string[] candidates =
        [
            "/sys/firmware/devicetree/base/model",
            "/proc/device-tree/model",
        ];

        foreach (string path in candidates)
        {
            try
            {
                string value = File.ReadAllText(path);
                int nulIndex = value.IndexOf('\0');
                string trimmed = (nulIndex >= 0 ? value[..nulIndex] : value).Trim();
                if (trimmed.Length > 0)
                {
                    return trimmed;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Device tree is typically absent on ACPI-based systems (e.g. ARM64 cloud VMs).
            }
        }

        return null;
    }

    [SupportedOSPlatform("macos")]
    private static string? GetCpuNameMacOS()
    {
        try
        {
            const string name = "machdep.cpu.brand_string";
            nuint length = 0;

            if (sysctlbyname(name, IntPtr.Zero, ref length, IntPtr.Zero, 0) != 0 || length == 0)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                if (sysctlbyname(name, buffer, ref length, IntPtr.Zero, 0) != 0)
                {
                    return null;
                }

                return Marshal.PtrToStringAnsi(buffer)?.Trim();
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    [DllImport("libSystem.dylib", EntryPoint = "sysctlbyname", CharSet = CharSet.Ansi)]
    private static extern int sysctlbyname(
        string name, IntPtr oldp, ref nuint oldlenp, IntPtr newp, nuint newlen);
}

internal static partial class NativeMethods
{
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsProcessorFeaturePresent(uint feature);
}
