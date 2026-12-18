using BalanceEmailer.Data.Entities;

namespace BalanceEmailer.Services;

/// <summary>
/// Renders a <see cref="SoaHeader"/> and its <see cref="SoaItem"/> rows into PDF bytes.
/// </summary>
public interface ISoaPdfRenderer
{
    byte[] RenderPdf(SoaHeader header);
}
