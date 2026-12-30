using System;
using UnityEngine;

namespace LoogaSoft.Instancing
{
    /// <summary>
    /// Marks a serialized setting that a graphics option also sets, for example of a renderer feature. While the quality table of the
    /// graphics options has a start quality, the option gives the setting, and the inspector shows the field read-only.
    /// </summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class GraphicsOptionFieldAttribute : PropertyAttribute
    {
        /// <param name="optionId">The id of the graphics option.</param>
        public GraphicsOptionFieldAttribute(string optionId)
        {
            OptionId = optionId;
        }

        public string OptionId { get; }
    }
}
