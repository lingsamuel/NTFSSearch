using System.Text.Json.Serialization;

namespace NtfsSearch.Core;

internal sealed record GrowthSettings(bool Enabled = true, bool Archive = true, int PerVolumeMiB = 64,
    int LimitMiB = 500, int Days = 30, int DiskMiB = 1024, int BucketMinutes = 5, int SampleMinutes = 1,
    int WriteMinutes = 480)
{
    private static readonly GrowthSettings Defaults = new();

    // 读取旧配置时只恢复损坏的字段，不能因数值错误重新开启用户已关闭的记录或存档。
    internal GrowthSettings Normalize() => this with
    {
        PerVolumeMiB = PerVolumeMiB > 0 ? PerVolumeMiB : Defaults.PerVolumeMiB,
        LimitMiB = LimitMiB > 0 ? LimitMiB : Defaults.LimitMiB,
        Days = Days > 0 ? Days : Defaults.Days,
        DiskMiB = DiskMiB > 0 ? DiskMiB : Defaults.DiskMiB,
        BucketMinutes = BucketMinutes > 0 ? BucketMinutes : Defaults.BucketMinutes,
        SampleMinutes = SampleMinutes > 0 ? SampleMinutes : Defaults.SampleMinutes,
        WriteMinutes = WriteMinutes > 0 ? WriteMinutes : Defaults.WriteMinutes
    };

    [JsonIgnore]
    internal bool Valid => this == Normalize();

    internal long Budget(int volumes) => Enabled ? Math.Min((long)PerVolumeMiB * volumes, LimitMiB) << 20 : 0;
}
