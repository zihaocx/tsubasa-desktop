using System.Xml.Linq;

namespace TsubasaDesk.Tests;

public sealed class AppInputTemplateTests
{
    [Fact]
    public void InputStyles_UseNativeTextBoxAndPasswordBoxTemplates()
    {
        var document = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "App.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        foreach (var key in new[] { "InputBox", "PasswordInput" })
        {
            var style = Assert.Single(
                document.Descendants().Where(element =>
                    element.Name.LocalName == "Style" &&
                    element.Attribute(x + "Key")?.Value == key));
            var setters = style.Elements()
                .Where(element => element.Name.LocalName == "Setter")
                .ToArray();

            Assert.Contains(setters, setter => setter.Attribute("Property")?.Value == "Foreground");
            Assert.DoesNotContain(setters, setter => setter.Attribute("Property")?.Value == "Template");
        }
    }
}
