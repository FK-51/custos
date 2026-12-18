using System.Diagnostics;
using System.Globalization;
using Custos.Core.Foundations;
using Custos.Core.Util;
using Custos.Web.Lab;

namespace Custos.Web.Performance;

/// <summary>
/// Web 群の基盤の、性能の計測で使う観測と操作。アプリのコンテナの cgroup、管理側のコンテナ（ops）の /proc、プロキシのコンテナ（edge）の tc、
/// 利用者側のコンテナ（client）の cpuset を、docker exec と docker update で読み書きする。
/// </summary>
public sealed class WebPerformanceHost : IPerformanceHost
{
    private readonly Lab.Lab _lab;

    /// <summary>作る。</summary>
    public WebPerformanceHost(Lab.Lab lab)
    {
        ArgumentNullException.ThrowIfNull(lab);
        _lab = lab;
    }

    /// <inheritdoc />
    public string? Profile => _lab.State.Profile;

    /// <inheritdoc />
    public async Task<double> ReferenceWorkloadMsAsync(CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var result = await _lab.Docker.RunAsync(["exec", Containers.Ops(_lab.Project), "sh", "-c", "i=0; while [ $i -lt 30000 ]; do i=$((i+1)); done"], TimeSpan.FromMinutes(1), cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? watch.Elapsed.TotalMilliseconds : 0;
    }

    /// <inheritdoc />
    public async Task<double> AppMemoryMbAsync(CancellationToken cancellationToken)
    {
        var result = await _lab.Docker.RunAsync(["exec", Containers.App(_lab.Project), "sh", "-c", "cat /sys/fs/cgroup/memory.current"], TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        return long.TryParse(result.StandardOutput.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes) ? Math.Round(bytes / 1048576.0, 1) : 0;
    }

    /// <inheritdoc />
    public async Task<(long Total, long Steal)> CpuStatAsync(CancellationToken cancellationToken)
    {
        var result = await _lab.Docker.RunAsync(["exec", Containers.Ops(_lab.Project), "sh", "-c", "head -1 /proc/stat"], TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        var parts = result.StandardOutput.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(p => long.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0).ToList();
        return parts.Count >= 8 ? (parts.Sum(), parts[7]) : (0, 0);
    }

    /// <summary>ホストのスワップの出し入れの累計（/proc/vmstat の pswpin + pswpout。ページ数）。</summary>
    public async Task<long> SwapActivityAsync(CancellationToken cancellationToken)
    {
        var result = await _lab.Docker.RunAsync(["exec", Containers.Ops(_lab.Project), "sh", "-c", "grep -E '^(pswpin|pswpout) ' /proc/vmstat"], TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length == 2)
            .Sum(p => long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0);
    }

    /// <inheritdoc />
    public async Task<ProfileReadings> ReadProfileAsync(CancellationToken cancellationToken)
    {
        var cgroup = await _lab.Docker.RunAsync(["exec", Containers.App(_lab.Project), "sh", "-c", "cat /sys/fs/cgroup/cpuset.cpus.effective 2>/dev/null; echo '|'; cat /sys/fs/cgroup/memory.max 2>/dev/null; echo '|'; cat /sys/fs/cgroup/cpu.max 2>/dev/null"], TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        var netem = await _lab.Docker.RunAsync(["exec", Containers.Edge(_lab.Project), "sh", "-c", "tc qdisc show 2>/dev/null"], TimeSpan.FromSeconds(20), cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ProfileReadings(cgroup.StandardOutput, netem.StandardOutput);
    }

    /// <inheritdoc />
    public async Task<string> LoadCpusetAsync(CancellationToken cancellationToken)
    {
        var inspect = await _lab.Docker.InspectAsync(Containers.Client(_lab.Project, 1), cancellationToken).ConfigureAwait(false);
        return inspect?["HostConfig"]?["CpusetCpus"]?.GetValue<string>() ?? string.Empty;
    }

    /// <inheritdoc />
    public async Task SetLoadCpusetAsync(string cpuset, CancellationToken cancellationToken) =>
        await _lab.Docker.RunAsync(["update", "--cpuset-cpus", cpuset, Containers.Client(_lab.Project, 1)], TimeSpan.FromSeconds(30), cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int> HostCpuCountAsync(CancellationToken cancellationToken)
    {
        var cpus = await _lab.Docker.RunCheckedAsync(["info", "--format", "{{.NCPU}}"], "docker info", TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        return int.Parse(cpus.Trim(), CultureInfo.InvariantCulture);
    }
}
