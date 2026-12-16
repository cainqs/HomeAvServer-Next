using System.Windows.Forms;

namespace HomeAvServer.Controls
{
    /// <summary>开启双缓冲的 FlowLayoutPanel，减少缩放/滚动时的闪烁与重绘开销。</summary>
    public class BufferedFlowLayoutPanel : FlowLayoutPanel
    {
        public BufferedFlowLayoutPanel()
        {
            DoubleBuffered = true;
        }
    }
}
