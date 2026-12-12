using SpaceLens.Tasks;

namespace SpaceLens.App;

public partial class TaskManagerView
{
    private ProcessGpuSampler? gpuSession;
    private GpuSnapshot? gpuData;
    private bool WantsGpu => Metric is ProcessMetric.Gpu or ProcessMetric.Dedicated;
    private const string GpuHelp = "进程取最忙物理引擎的使用率，程序组取成员中的最高值。各方块占相对面积，不能相加推算整机使用率。专用显存按已知进程及适配器合计。未取得读数时显示 —。";

    private void UpdateGpuSession()
    {
        if (active && WantsGpu)
        {
            gpuSession ??= new();
            return;
        }
        gpuData = null;
        if (gpuSession is not { } previous) return;
        gpuSession = null;
        _ = Task.Run(previous.Dispose);
    }

}
