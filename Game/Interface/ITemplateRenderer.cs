namespace SpaceBattle.Lib;

/// <summary>
/// Renders a template using the provided data model.
/// </summary>
public interface ITemplateRenderer
{
    string Render(object model);
}
