using System;

namespace Esiur.Resource;

/// <summary>
/// A property getter threw while <see cref="Instance"/> read the resource's state, for example to
/// answer an attach. <see cref="Exception.InnerException"/> is what the getter threw.
/// </summary>
public sealed class PropertyReadException : Exception
{
    /// <summary>The name of the property whose getter threw.</summary>
    public string PropertyName { get; }

    /// <summary>The link of the resource, when it has one.</summary>
    public string ResourceLink { get; }

    public PropertyReadException(string propertyName, string resourceLink, Exception innerException)
        : base($"Property `{propertyName}` of `{resourceLink}` could not be read.", innerException)
    {
        PropertyName = propertyName;
        ResourceLink = resourceLink;
    }
}
