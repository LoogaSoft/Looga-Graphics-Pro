using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;

namespace LoogaSoft.Lighting.Tests
{
    public sealed class LoogaFoliagePropertyTests
    {
        private const string FieldsPath = "Packages/com.loogasoft.loogagraphicspro/Shaders/Foliage/LoogaFoliageMaterialFields.hlsl";

        // Unity draws no instances of a shader that uses a material value without a property.
        [TestCase("LoogaSoft/Foliage", false)]
        [TestCase("LoogaSoft/Foliage Voxel", false)]
        [TestCase("LoogaSoft/Grass", true)]
        public void EachSharedMaterialValueHasAProperty(string shaderName, bool usesWindTint)
        {
            var shader = Shader.Find(shaderName);
            Assert.That(shader, Is.Not.Null);
            string fields = File.ReadAllText(Path.GetFullPath(FieldsPath));
            string[] names = Regex.Matches(fields, @"^(?:float|int)\d?\s+(_\w+);", RegexOptions.Multiline)
                .Cast<Match>().Select(match => match.Groups[1].Value).ToArray();
            Assert.That(names.Length, Is.GreaterThan(40), "The test must read the shared material values.");
            string[] missing = names.Where(name => shader.FindPropertyIndex(name) < 0 &&
                (usesWindTint || !name.StartsWith("_WindTint"))).ToArray();
            Assert.That(missing, Is.Empty);
        }
    }
}
