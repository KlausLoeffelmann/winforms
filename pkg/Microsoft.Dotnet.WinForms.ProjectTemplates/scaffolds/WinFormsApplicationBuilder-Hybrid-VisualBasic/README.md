# Visual Basic Blazor Hybrid Application Builder scaffold: disabled

This source-only scaffold for dotnet/winforms#14967 pairs a Visual Basic WinForms host with
a separate C# Razor class library. The VB project owns the form, startup, configuration,
and shared host. The C# project compiles the Razor component. This is not an all-VB Razor project.

The scaffold is outside the template package and has no template metadata. It cannot be
created with `dotnet new` or through Visual Studio template discovery. Like the
[C# scaffold](../WinFormsApplicationBuilder-Hybrid-CSharp), both runtime factories reject
activation until public WinForms startup/shutdown registration and awaitable `BlazorWebView`
cleanup are approved and integrated. The parameterless form creates a native panel only.
Do not remove the activation gates to run it.

To compile the projects and check the gates without starting a browser, follow the
[Hybrid scaffold checks](../../tests/README.md#gated-hybrid-scaffold). These require
matching .NET 12 prototype WinForms assemblies and the development hosting package.
