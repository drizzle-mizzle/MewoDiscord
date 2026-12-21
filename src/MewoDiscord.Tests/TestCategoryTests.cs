using System.Reflection;

namespace MewoDiscord.Tests;

[Trait("Category", "Offline")]
public class TestCategoryTests
{
    [Fact]
    public void EveryTestHasExactlyOneExecutionCategory()
    {
        foreach (var type in typeof(TestCategoryTests).Assembly.GetTypes())
        {
            foreach (var method in type.GetMethods().Where(m => m.IsDefined(typeof(FactAttribute))))
            {
                var categories = type.CustomAttributes.Concat(method.CustomAttributes)
                    .Where(t => t.AttributeType == typeof(TraitAttribute) && (string?)t.ConstructorArguments[0].Value == "Category")
                    .Select(t => (string?)t.ConstructorArguments[1].Value).ToList();
                Assert.True(categories.Count == 1 && categories[0] is "Offline" or "Network", $"{type.Name}.{method.Name}");
            }
        }
    }
}
