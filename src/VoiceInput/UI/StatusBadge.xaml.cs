using System.Windows.Controls;

namespace VoiceInput.UI;

/// <summary>Coloured dot plus status text ("就绪", "正在听写…"); binds to <see cref="AppModel"/>.</summary>
public partial class StatusBadge : UserControl
{
    public StatusBadge() => InitializeComponent();
}
