using System.Diagnostics;
using System.Globalization;

namespace SmartCut.Core.Llm;

/// <summary>The NVIDIA card nvidia-smi reports, and which local model tier it can carry.</summary>
public sealed record GpuInfo(string Name, double MemoryGb)
{
    /// <summary>Room left beside the model for the context and the desktop.</summary>
    public const double HeadroomGb = 1.0;

    /// <summary>ModelDialog._gpu_line: nvidia-smi --query-gpu=name,memory.total; null without an NVIDIA card or driver.</summary>
    public static GpuInfo? Detect()
    {
        string exe = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows", "System32", "nvidia-smi.exe");
        if (!File.Exists(exe))
        {
            return null;
        }
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("--query-gpu=name,memory.total");
            info.ArgumentList.Add("--format=csv,noheader");
            using Process process = Process.Start(info)!;
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(6000))
            {
                process.Kill();
                return null;
            }
            return Parse(output);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>The first line of "NVIDIA GeForce RTX 4070, 12282 MiB".</summary>
    public static GpuInfo? Parse(string output)
    {
        string line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        string[] parts = line.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || parts[0].Length == 0)
        {
            return null;
        }
        string number = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double mib)
            ? new GpuInfo(parts[0], mib / 1024.0)
            : null;
    }

    /// <summary>
    /// The largest tier whose video memory need plus <see cref="HeadroomGb"/> fits the card;
    /// the fast tier without a card (it also runs on the CPU, only slower).
    /// </summary>
    public static ModelTier Recommend(GpuInfo? gpu, IReadOnlyList<ModelTier>? catalog = null)
    {
        var tiers = (catalog ?? LocalModels.Catalog).OrderBy(t => t.VramGb).ToList();
        if (gpu is null)
        {
            return tiers[0];
        }
        return tiers.LastOrDefault(t => t.VramGb + HeadroomGb <= gpu.MemoryGb) ?? tiers[0];
    }
}
