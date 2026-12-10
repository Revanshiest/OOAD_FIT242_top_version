using Scriban;
using Scriban.Runtime;

namespace SpaceBattle.Lib;

/// <summary>
/// Parses and renders Scriban templates loaded from <c>.txt</c> files.
/// </summary>
public sealed class ScribanTemplateRenderer : ITemplateRenderer
{
    private readonly Template _template;

    private ScribanTemplateRenderer(string templateContent, string sourceName)
    {
        var template = Template.Parse(templateContent, sourceName);
        if (template.HasErrors)
        {
            var errors = string.Join(Environment.NewLine, template.Messages);
            throw new InvalidOperationException($"Failed to parse template '{sourceName}':{Environment.NewLine}{errors}");
        }

        _template = template;
    }

    public static ScribanTemplateRenderer FromFile(string templatePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templatePath);

        if (!File.Exists(templatePath))
        {
            throw new FileNotFoundException($"Template file not found: '{templatePath}'.", templatePath);
        }

        return new ScribanTemplateRenderer(File.ReadAllText(templatePath), templatePath);
    }

    public string Render(object model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var scriptObject = new ScriptObject();
        scriptObject.Import(model, renamer: member => member.Name);

        var context = new TemplateContext
        {
            MemberRenamer = member => member.Name,
            StrictVariables = true
        };
        context.PushGlobal(scriptObject);

        return _template.Render(context);
    }
}
