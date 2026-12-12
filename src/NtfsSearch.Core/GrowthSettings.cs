using System.Text.Json.Serialization;

namespace NtfsSearch.Core;

internal sealed record GrowthSettings(bool Enabled = true, bool Archive = true, int PerVolumeMiB = 64,
    int LimitMiB = 500, int Days = 30, int DiskMiB = 1024, int BucketMinutes = 5, int SampleMinutes = 1,
    int WriteMinutes = 480)
{
    [JsonIgnore]
    internal bool Valid => PerVolumeMiB > 0 && LimitMiB > 0 && Days > 0 && DiskMiB > 0 &&
        BucketMinutes > 0 && SampleMinutes > 0 && WriteMinutes > 0;

    internal long Budget(int volumes) => Enabled ? Math.Min((long)PerVolumeMiB * volumes, LimitMiB) << 20 : 0;
}
