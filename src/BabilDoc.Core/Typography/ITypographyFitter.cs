namespace BabilDoc.Core.Typography;

/// <summary>
/// Applies 4-Tier fitting algorithm across document runs, paragraphs, and tables.
/// </summary>
public interface ITypographyFitter
{
    void FitParagraph(object paragraphElement, double availableWidth, double originalWidth);
    void FitTable(object tableElement);
}
