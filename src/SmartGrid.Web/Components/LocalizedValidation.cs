using System.ComponentModel.DataAnnotations;

namespace SmartGrid.Web.Components;

// An attribute can only hold a constant, so the Serbian text of the message is held here and shown in the language of the installation.

/// <summary><see cref="RequiredAttribute"/> whose message is shown in the language of the installation.</summary>
public sealed class RequiredTextAttribute(string message) : RequiredAttribute
{
    public override string FormatErrorMessage(string name) => L(message);
}

/// <summary><see cref="CompareAttribute"/> whose message is shown in the language of the installation.</summary>
public sealed class CompareTextAttribute(string otherProperty, string message) : CompareAttribute(otherProperty)
{
    public override string FormatErrorMessage(string name) => L(message);
}
