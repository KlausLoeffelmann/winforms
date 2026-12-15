// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ComponentModel;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.WinForms;

namespace System.Windows.Forms.Tests;

/// <summary>
///  Exercises opt-in synchronous UI scopes without changing service-free activation.
/// </summary>
/// <remarks>
///  <para>
///   Scoped forms use base-last disposal. Modal and application tests own their STA and message loop.
///  </para>
/// </remarks>
[Collection("Sequential")]
public class WinFormsUiScopeTests
{
    [WinFormsFact]
    public void DialogRegistration_IsIdempotentAndPreservesApplicationReplacement()
    {
        Assert.Throws<ArgumentNullException>("services", () =>
            WinFormsServiceCollectionExtensions.AddWinFormsDialogs(null!));
        WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder()
            .UseHost(new HostBuilder())
            .UseScopedStartupForm(_ => new Form());
        IServiceCollection services = builder.Services;
        var replacement = Moq.Mock.Of<IWinFormsDialogService>();
        services.AddSingleton(replacement);
        services.AddWinFormsDialogs().Should().BeSameAs(services);
        services.AddWinFormsDialogs();
        using WinFormsApplication application = builder.Build();

        application.Host!.Services.GetRequiredService<IWinFormsDialogService>().Should().BeSameAs(replacement);
        services.Count(descriptor => descriptor.ServiceType == typeof(IWinFormsDialogService)).Should().Be(1);
    }

    [WinFormsFact]
    public void DialogService_UnavailableScopeAndDisposedApplication_RejectBeforeFactory()
    {
        WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder()
            .UseHost(new HostBuilder())
            .UseStartupForm<Form>();
        builder.Services.AddWinFormsDialogs();
        using WinFormsApplication application = builder.Build();
        var dialogs = application.Host!.Services.GetRequiredService<IWinFormsDialogService>();
        int calls = 0;
        Form CreateDialog(IServiceProvider _)
        {
            calls++;
            return new Form();
        }

        Assert.Throws<ArgumentNullException>("formFactory", () => dialogs.ShowDialog(null!));
        Assert.Throws<InvalidOperationException>(() => application.UiScope);
        Assert.Throws<InvalidOperationException>(() => dialogs.ShowDialog(CreateDialog));
        application.ActivateStartup();
        Assert.Throws<InvalidOperationException>(() => dialogs.ShowDialog(CreateDialog));
        application.Dispose();
        Assert.Throws<ObjectDisposedException>(() => application.UiScope);
        Assert.Throws<ObjectDisposedException>(() => dialogs.ShowDialog(CreateDialog));
        Assert.Equal(0, calls);
    }

    [WinFormsFact]
    public void DialogService_WrongThreadStoppingAndForeignOwner_RejectBeforeFactory()
    {
        List<string> log = [];
        WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder()
            .UseHost(new HostBuilder())
            .UseScopedApplicationContext((_, scopes) => new ApplicationContext(CreateForm(scopes, "main").Form));
        builder.Services.AddSingleton(new DisposalLog(log));
        builder.Services.AddSingleton<RootDependency>();
        builder.Services.AddScoped<Dependency>();
        builder.Services.AddWinFormsDialogs();
        using WinFormsApplication application = builder.Build();
        var dialogs = application.Host!.Services.GetRequiredService<IWinFormsDialogService>();
        Assert.Throws<InvalidOperationException>(() => application.UiScope);
        application.ActivateStartup();
        WinFormsUiScope uiScope = application.UiScope;
        int calls = 0;
        Form CreateDialog(IServiceProvider _)
        {
            calls++;
            return new Form();
        }

        RunOnSta(() =>
        {
            Assert.Throws<InvalidOperationException>(() => application.UiScope);
            Assert.Throws<InvalidOperationException>(() => dialogs.ShowDialog(CreateDialog));
        });
        using WinFormsUiScope otherApplication = new(application.Host.Services);
        WinFormsFormScope foreignOwner = CreateForm(otherApplication, "foreign");
        Assert.Throws<InvalidOperationException>(() => dialogs.ShowDialog(CreateDialog, foreignOwner));
        uiScope.BeginStopping();
        Assert.Throws<InvalidOperationException>(() => application.UiScope);
        Assert.Throws<InvalidOperationException>(() => dialogs.ShowDialog(CreateDialog));
        Assert.Equal(0, calls);
        otherApplication.Dispose();
    }

    [WinFormsFact]
    public void DialogService_FactoryAndCleanupFailures_PreserveBothAndAllowFurtherActivation()
    {
        List<string> log = [];
        WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder()
            .UseHost(new HostBuilder())
            .UseScopedApplicationContext((_, scopes) => new ApplicationContext(CreateForm(scopes, "main").Form));
        builder.Services.AddSingleton(new DisposalLog(log));
        builder.Services.AddSingleton<RootDependency>();
        builder.Services.AddScoped<Dependency>();
        builder.Services.AddWinFormsDialogs();
        using WinFormsApplication application = builder.Build();
        application.ActivateStartup();
        var dialogs = application.Host!.Services.GetRequiredService<IWinFormsDialogService>();
        InvalidOperationException original = new("Dialog construction failed.");
        InvalidOperationException cleanup = new("Dialog scope disposal failed.");
        Dependency? dependency = null;

        AggregateException failure = Assert.Throws<AggregateException>(() => dialogs.ShowDialog(services =>
        {
            dependency = services.GetRequiredService<Dependency>();
            dependency.DisposeFailure = cleanup;
            throw original;
        }));

        Assert.Equal<Exception>([original, cleanup], failure.InnerExceptions);
        Assert.Equal(1, dependency!.DisposeCount);
        using WinFormsFormScope next = CreateForm(application.UiScope, "next");
        Assert.False(next.Form.IsDisposed);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void DialogService_RealRun_IsolatesScopesAndRetainsOwnerUntilModalReturn(
        bool componentManager, bool disposeOwnerDuringModal, bool owned)
    {
        using AppContextSwitchScope switchScope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            List<string> log = [];
            ScopedForm? main = null;
            Dependency? applicationDependency = null;
            Dependency? dialogDependency = null;
            Exception? callbackFailure = null;
            WinFormsApplication? application = null;
            WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder()
                .UseHost(new HostBuilder())
                .UseScopedApplicationContext((services, scopes) =>
                {
                    Assert.Same(scopes, application!.UiScope);
                    applicationDependency = services.GetRequiredService<Dependency>();
                    applicationDependency.Name = "application";
                    var dialogs = services.GetRequiredService<IWinFormsDialogService>();
                    Assert.Same(dialogs, application.Host!.Services.GetRequiredService<IWinFormsDialogService>());
                    WinFormsFormScope owner = CreateForm(scopes, "main");
                    main = (ScopedForm)owner.Form;
                    main.Shown += (_, _) => main.BeginInvoke(() =>
                    {
                        try
                        {
                            int dialogCount = disposeOwnerDuringModal ? 1 : 2;
                            for (int i = 0; i < dialogCount; i++)
                            {
                                Dependency? previous = dialogDependency;
                                ScopedForm? dialog = null;
                                DialogResult result = dialogs.ShowDialog(provider =>
                                {
                                    dialogDependency = provider.GetRequiredService<Dependency>();
                                    Assert.NotSame(previous, dialogDependency);
                                    Assert.NotSame(applicationDependency, dialogDependency);
                                    Assert.NotSame(main.Dependency, dialogDependency);
                                    dialog = new ScopedForm(dialogDependency, "dialog");
                                    dialog.Shown += (_, _) => dialog.BeginInvoke(() =>
                                    {
                                        try
                                        {
                                            Assert.Same(owned ? main : null, dialog.Owner);
                                            if (disposeOwnerDuringModal)
                                            {
                                                owner.Dispose();
                                                Assert.Equal(0, main.Dependency.DisposeCount);
                                                Assert.Equal(0, dialogDependency.DisposeCount);
                                            }
                                            else
                                            {
                                                dialog.DialogResult = DialogResult.OK;
                                            }
                                        }
                                        catch (Exception exception)
                                        {
                                            callbackFailure = exception;
                                            dialog.Close();
                                        }
                                    });
                                    return dialog;
                                }, owned ? owner : null);
                                Assert.True(dialog!.IsDisposed);
                                Assert.Equal(1, dialogDependency!.DisposeCount);
                                Assert.Equal(disposeOwnerDuringModal ? 1 : 0, main.Dependency.DisposeCount);
                                Assert.Equal(0, applicationDependency.DisposeCount);
                                if (!disposeOwnerDuringModal)
                                {
                                    Assert.Equal(DialogResult.OK, result);
                                }
                            }
                        }
                        catch (Exception exception)
                        {
                            callbackFailure ??= exception;
                        }
                        finally
                        {
                            main.Close();
                        }
                    });
                    return new ApplicationContext(main);
                });
            builder.Services.AddSingleton(new DisposalLog(log));
            builder.Services.AddSingleton<RootDependency>();
            builder.Services.AddScoped<Dependency>();
            builder.Services.AddWinFormsDialogs();
            using (application = builder.Build())
            {
                application.Run(TestContext.Current.CancellationToken);
            }

            if (callbackFailure is not null)
            {
                ExceptionDispatchInfo.Throw(callbackFailure);
            }

            Assert.Equal(1, main!.Dependency.DisposeCount);
            Assert.Equal(1, applicationDependency!.DisposeCount);
            Assert.True(log.IndexOf("dialog service") < log.IndexOf("main service"));
            Assert.True(log.IndexOf("main service") < log.IndexOf("application service"));
            Assert.Equal("host", log[^1]);
        });
    }

    [WinFormsFact]
    public void DirectDispose_ReleasesFormScopeAfterBorrowingControlsAndComponents()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope first = CreateForm(application, "first");
        WinFormsFormScope second = CreateForm(application, "second");
        var form = (ScopedForm)first.Form;
        var other = (ScopedForm)second.Form;
        first.Assign(form.Child, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>());
        first.Assign(form.Worker, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>());
        Assert.Same(form.Dependency, form.Child.Dependency);
        Assert.Same(form.Dependency, form.Worker.Dependency);
        Assert.NotSame(form.Dependency, other.Dependency);
        other.Controls.Add(form.Child);
        Assert.Throws<InvalidOperationException>(() =>
            second.Assign(form.Child, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>()));
        form.Controls.Add(form.Child);

        form.Dispose();

        Assert.True(form.IsDisposed);
        Assert.True(form.Child.AliveDuringDispose);
        Assert.True(form.Worker.AliveDuringDispose);
        Assert.Equal(1, form.Dependency.DisposeCount);
        Assert.Equal(Environment.CurrentManagedThreadId, form.Dependency.DisposeThread);
        Assert.Equal(0, other.Dependency.DisposeCount);
        Assert.Null(form.RuntimeDispose);
        first.Dispose();
        form.Dispose();
        Assert.Equal(1, form.Dependency.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => first.Assign(form.Child, (_, _) => { }));
    }

    [WinFormsFact]
    public void DirectDispose_ChildDisposedHandlerCannotReenterParentTeardown()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope parent = application.CreateForm(_ => new Form());
        WinFormsFormScope child = CreateForm(application, "child", parent);
        var childForm = (ScopedForm)child.Form;
        bool parentDisposedDuringChildCleanup = false;
        childForm.Disposed += (_, _) =>
        {
            parent.Form.Dispose();
            parentDisposedDuringChildCleanup = parent.Form.IsDisposed;
            log.Add("child Disposed handler finished");
        };
        parent.Form.Disposed += (_, _) => log.Add("parent Disposed");

        parent.Form.Dispose();

        Assert.False(parentDisposedDuringChildCleanup);
        Assert.True(childForm.IsDisposed);
        Assert.True(parent.Form.IsDisposed);
        Assert.Equal(1, childForm.Dependency.DisposeCount);
        Assert.Equal(["child UI", "child Disposed handler finished", "child service", "parent Disposed"], log);
    }

    [WinFormsFact]
    public void OwnerClose_DisposesDescendantsBeforeOwnerAndRejectsCrossOwnerUse()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        using WinFormsUiScope otherApplication = new(provider);
        WinFormsFormScope parent = CreateForm(application, "parent");
        WinFormsFormScope child = CreateForm(application, "child", parent);
        _ = CreateForm(application, "grandchild", child);
        Assert.Throws<InvalidOperationException>(() => otherApplication.CreateForm(_ => new Form(), parent));
        Assert.Throws<InvalidOperationException>(() =>
            parent.Assign(((ScopedForm)child.Form).Child, (_, _) => { }));
        Assert.Throws<InvalidOperationException>(() => application.CreateForm(_ => parent.Form));
        Assert.False(parent.Form.IsDisposed);

        parent.Form.Close();

        Assert.Equal(
            ["parent UI", "child UI", "grandchild UI", "grandchild service", "child service", "parent service"],
            log);
        Assert.Throws<ObjectDisposedException>(() => application.CreateForm(_ => new Form(), parent));
    }

    [WinFormsFact]
    public void OwnerClose_ShownModelessChild_ClearsOwnershipAndDisposesBothScopes()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope parent = CreateForm(application, "parent");
        WinFormsFormScope child = CreateForm(application, "child", parent);
        var parentForm = (ScopedForm)parent.Form;
        var childForm = (ScopedForm)child.Form;
        childForm.FormClosed += (_, e) => log.Add($"child closed: {e.CloseReason}");
        parentForm.FormClosed += (_, _) => log.Add("parent closed");

        parent.Show();
        child.Show();

        Assert.True(parentForm.IsHandleCreated);
        Assert.True(childForm.IsHandleCreated);
        Assert.Same(parentForm, childForm.Owner);
        Assert.Same(childForm, Assert.Single(parentForm.OwnedForms));

        parentForm.Close();

        Assert.True(childForm.IsDisposed);
        Assert.True(parentForm.IsDisposed);
        Assert.False(childForm.IsHandleCreated);
        Assert.False(parentForm.IsHandleCreated);
        Assert.Null(childForm.Owner);
        Assert.Empty(parentForm.OwnedForms);
        Assert.Equal(1, childForm.Dependency.DisposeCount);
        Assert.Equal(1, parentForm.Dependency.DisposeCount);
        Assert.Equal(
            ["child closed: FormOwnerClosing", "parent closed", "parent UI", "child UI", "child service", "parent service"],
            log);
    }

    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Show_AlreadyVisible_PreservesWindowAndScope(bool owned)
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope? owner = owned ? CreateForm(application, "owner") : null;
        owner?.Show();
        WinFormsFormScope lifetime = CreateForm(application, "form", owner);
        var form = (ScopedForm)lifetime.Form;
        lifetime.Show();
        nint handle = form.Handle;
        form.Text = "Updated window title";

        lifetime.Show();

        Assert.True(form.Visible);
        Assert.False(form.IsDisposed);
        Assert.Equal(handle, form.Handle);
        Assert.Equal("Updated window title", form.Text);
        Assert.Same(owner?.Form, form.Owner);
        Assert.Equal(0, form.Dependency.DisposeCount);

        lifetime.Dispose();

        Assert.True(form.IsDisposed);
        Assert.Equal(1, form.Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void CloseVetoHideAndHandleRecreation_DoNotEndScope()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope lifetime = CreateForm(application, "form");
        var form = (ScopedForm)lifetime.Form;
        bool cancel = true;
        form.FormClosing += (_, e) => e.Cancel = cancel;
        lifetime.Show();
        form.Close();
        Assert.False(form.IsDisposed);
        Assert.Equal(0, form.Dependency.DisposeCount);
        form.Hide();
        form.Recreate();
        Assert.Equal(0, form.Dependency.DisposeCount);
        lifetime.Show();
        cancel = false;
        form.Close();
        Assert.True(form.IsDisposed);
        Assert.Equal(1, form.Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void FactoryAndOwnerFailures_CleanAcceptedUiAndNewScope()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        Dependency? dependency = null;
        InvalidOperationException expected = new("Construction failed.");
        Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => application.CreateForm(services =>
        {
            dependency = services.GetRequiredService<Dependency>();
            throw expected;
        })));
        Assert.Equal(1, dependency!.DisposeCount);

        InvalidOperationException cleanupFailure = new("Activation scope cleanup failed.");
        AggregateException combined = Assert.Throws<AggregateException>(() => application.CreateForm(services =>
        {
            services.GetRequiredService<Dependency>().DisposeFailure = cleanupFailure;
            throw expected;
        }));
        Assert.Equal<Exception>([expected, cleanupFailure], combined.InnerExceptions);

        WinFormsFormScope parent = CreateForm(application, "parent");
        ScopedForm? abandoned = null;
        Assert.Throws<ObjectDisposedException>(() => application.CreateForm(services =>
        {
            parent.Dispose();
            return abandoned = new ScopedForm(services.GetRequiredService<Dependency>(), "abandoned");
        }, parent));
        Assert.True(abandoned!.IsDisposed);
        Assert.Equal(1, abandoned.Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void ScopeCreationFailure_DoesNotInvokeFactoryOrLoseApplicationScope()
    {
        FailingScopeFactory provider = new();
        using WinFormsUiScope application = new(provider);
        bool invoked = false;
        Assert.Same(provider.Failure, Assert.Throws<InvalidOperationException>(() =>
            application.CreateForm(_ =>
            {
                invoked = true;
                return new Form();
            })));
        Assert.False(invoked);
        Assert.False(provider.ApplicationScope.Disposed);
        application.Dispose();
        Assert.True(provider.ApplicationScope.Disposed);
    }

    [WinFormsFact]
    public void ContextFactory_CannotTransferAnotherApplicationsFormOwnership()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        using WinFormsUiScope otherApplication = new(provider);
        WinFormsFormScope foreign = CreateForm(otherApplication, "foreign");
        using ApplicationContext context = new(foreign.Form);

        Assert.Throws<InvalidOperationException>(() => application.CreateContext((_, _) => context));

        Assert.False(foreign.Form.IsDisposed);
        Assert.Equal(0, ((ScopedForm)foreign.Form).Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void ShowDialogFailure_DisposesPreviouslyAcceptedUiAndItsScope()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope lifetime = CreateForm(application, "form");
        lifetime.Show();

        Assert.Throws<InvalidOperationException>(() => lifetime.ShowDialog());

        Assert.True(lifetime.Form.IsDisposed);
        Assert.Equal(1, ((ScopedForm)lifetime.Form).Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void DisposalFailures_PreserveUiAndServiceErrorsAndContinueIndependentCleanup()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope first = CreateForm(application, "first");
        WinFormsFormScope second = CreateForm(application, "second");
        var firstForm = (ScopedForm)first.Form;
        InvalidOperationException uiFailure = new("UI cleanup failed.");
        InvalidOperationException serviceFailure = new("Service cleanup failed.");
        firstForm.Disposed += (_, _) => throw uiFailure;
        firstForm.Dependency.DisposeFailure = serviceFailure;

        AggregateException failure = Assert.Throws<AggregateException>(application.Dispose);

        Assert.Contains(uiFailure, failure.Flatten().InnerExceptions);
        Assert.Contains(serviceFailure, failure.Flatten().InnerExceptions);
        Assert.True(second.Form.IsDisposed);
        Assert.Equal(1, ((ScopedForm)second.Form).Dependency.DisposeCount);
        Assert.Equal(1, firstForm.Dependency.DisposeCount);
        Assert.Null(firstForm.RuntimeDispose);
        application.Dispose();
        Assert.Equal(1, firstForm.Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void DerivedDisposeFailureBeforeBase_StillReleasesScopeThroughLifetimeOwner()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        Dependency? dependency = null;
        ThrowingForm? form = null;
        WinFormsFormScope lifetime = application.CreateForm(services =>
        {
            dependency = services.GetRequiredService<Dependency>();
            return form = new ThrowingForm();
        });

        Assert.Same(form!.Failure, Assert.Throws<InvalidOperationException>(lifetime.Dispose));
        Assert.Equal(1, dependency!.DisposeCount);
        Assert.Null(form.RuntimeDispose);
        form.ThrowOnDispose = false;
        form.Dispose();
    }

    [WinFormsFact]
    public void OwnerDispose_ModelessChildFailsBeforeBase_DoesNotRetryChildOrSkipOtherCleanup()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        using ThrowingForm failingForm = new();
        WinFormsFormScope parent = CreateForm(application, "parent");
        WinFormsFormScope sibling = CreateForm(application, "sibling", parent);
        Dependency? failingDependency = null;
        WinFormsFormScope child = application.CreateForm(services =>
        {
            failingDependency = services.GetRequiredService<Dependency>();
            failingDependency.Name = "child";
            return failingForm;
        }, parent);

        try
        {
            parent.Show();
            sibling.Show();
            child.Show();
            Assert.Contains(failingForm, parent.Form.OwnedForms);

            Assert.Same(failingForm.Failure, Assert.Throws<InvalidOperationException>(parent.Dispose));

            Assert.Equal(1, failingForm.FailedDisposeAttempts);
            Assert.Null(failingForm.Owner);
            Assert.DoesNotContain(failingForm, parent.Form.OwnedForms);
            Assert.True(sibling.Form.IsDisposed);
            Assert.True(parent.Form.IsDisposed);
            Assert.Equal(1, failingDependency!.DisposeCount);
            Assert.Equal(1, ((ScopedForm)sibling.Form).Dependency.DisposeCount);
            Assert.Equal(1, ((ScopedForm)parent.Form).Dependency.DisposeCount);
            Assert.Equal(["parent UI", "child service", "sibling UI", "sibling service", "parent service"], log);
        }
        finally
        {
            failingForm.ThrowOnDispose = false;
        }
    }

    [WinFormsFact]
    public void AsyncOnlyService_IsExplicitlyUnsupportedBySynchronousScopeDisposal()
    {
        using ServiceProvider provider = new ServiceCollection().AddScoped<AsyncDependency>().BuildServiceProvider();
        using WinFormsUiScope application = new(provider);
        AsyncDependency? dependency = null;
        WinFormsFormScope lifetime = application.CreateForm(services =>
        {
            dependency = services.GetRequiredService<AsyncDependency>();
            return new Form();
        });

        Assert.Throws<InvalidOperationException>(lifetime.Dispose);
        Assert.True(lifetime.Form.IsDisposed);
        Assert.Equal(0, dependency!.DisposeCount);
    }

    [WinFormsFact]
    public void WrongThreadAndStopping_RejectBeforeFactoryAndLeaveOwnerUsableForCleanup()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope lifetime = CreateForm(application, "form");
        Exception? failure = null;
        Thread thread = new(() => failure = Record.Exception(lifetime.Dispose)) { IsBackground = true };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        Assert.IsType<InvalidOperationException>(failure);
        Assert.False(lifetime.Form.IsDisposed);
        application.BeginStopping();
        bool called = false;
        Assert.Throws<InvalidOperationException>(() => application.CreateForm(_ =>
        {
            called = true;
            return new Form();
        }));
        Assert.False(called);
        application.Dispose();
        Assert.True(lifetime.Form.IsDisposed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Run_ModalAndModelessScopesFinishBeforeApplicationScopeAndHost(
        bool componentManager, bool disposeOwnerDuringModal)
    {
        using AppContextSwitchScope switchScope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            List<string> log = [];
            Dependency? applicationDependency = null;
            ScopedForm? main = null;
            ScopedForm? hidden = null;
            ScopedForm? dialog = null;
            RootDependency? root = null;
            Exception? callbackFailure = null;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseScopedApplicationContext((services, scopes) =>
                {
                    applicationDependency = services.GetRequiredService<Dependency>();
                    applicationDependency.Name = "application";
                    root = services.GetRequiredService<RootDependency>();
                    WinFormsFormScope mainLifetime = CreateForm(scopes, "main");
                    main = (ScopedForm)mainLifetime.Form;
                    hidden = (ScopedForm)CreateForm(scopes, "hidden").Form;
                    main.Shown += (_, _) => main.BeginInvoke(() =>
                    {
                        try
                        {
                            WinFormsFormScope modal = CreateForm(scopes, "dialog", mainLifetime);
                            dialog = (ScopedForm)modal.Form;
                            dialog.Shown += (_, _) => dialog.BeginInvoke(() =>
                            {
                                try
                                {
                                    Assert.Throws<InvalidOperationException>(() => modal.ShowDialog());
                                    if (disposeOwnerDuringModal)
                                    {
                                        WinFormsFormScope nested = CreateForm(scopes, "nested", modal);
                                        var nestedForm = (ScopedForm)nested.Form;
                                        nestedForm.Shown += (_, _) => nestedForm.BeginInvoke(() =>
                                        {
                                            try
                                            {
                                                main.Dispose();
                                                Assert.Equal(0, main.Dependency.DisposeCount);
                                                Assert.Equal(0, dialog.Dependency.DisposeCount);
                                                Assert.Equal(0, nestedForm.Dependency.DisposeCount);
                                            }
                                            catch (Exception exception)
                                            {
                                                callbackFailure = exception;
                                                nestedForm.Close();
                                            }
                                        });
                                        nested.ShowDialog();
                                        Assert.Equal(1, nestedForm.Dependency.DisposeCount);
                                        Assert.Equal(0, main.Dependency.DisposeCount);
                                        Assert.Equal(0, dialog.Dependency.DisposeCount);
                                    }
                                    else
                                    {
                                        dialog.DialogResult = DialogResult.OK;
                                    }
                                }
                                catch (Exception exception)
                                {
                                    callbackFailure = exception;
                                    dialog.Close();
                                }
                            });
                            DialogResult result = modal.ShowDialog();
                            if (!disposeOwnerDuringModal)
                            {
                                Assert.Equal(DialogResult.OK, result);
                                Assert.Equal(0, main.Dependency.DisposeCount);
                            }

                            Assert.True(dialog.IsDisposed);
                            Assert.Equal(1, dialog.Dependency.DisposeCount);
                            Assert.Equal(0, applicationDependency.DisposeCount);
                        }
                        catch (Exception exception)
                        {
                            callbackFailure ??= exception;
                        }
                        finally
                        {
                            main.Close();
                        }
                    });
                    return new ApplicationContext(main);
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton(new DisposalLog(log));
                    services.AddSingleton<RootDependency>();
                    services.AddScoped<Dependency>();
                }))
                .Build();
            application.Run(TestContext.Current.CancellationToken);
            if (callbackFailure is not null)
            {
                ExceptionDispatchInfo.Throw(callbackFailure);
            }

            Assert.NotNull(dialog);
            Assert.True(main!.IsDisposed);
            Assert.True(hidden!.IsDisposed);
            Assert.Equal(1, main.Dependency.DisposeCount);
            Assert.Equal(1, hidden.Dependency.DisposeCount);
            Assert.Equal(1, applicationDependency!.DisposeCount);
            Assert.True(application.UiCompletion.IsCompletedSuccessfully);
            Assert.True(root!.Disposed);
            Assert.True(log.IndexOf("dialog service") < log.IndexOf("main service"));
            Assert.True(log.IndexOf("main service") < log.IndexOf("application service"));
            Assert.True(log.IndexOf("hidden service") < log.IndexOf("application service"));
            Assert.Equal("host", log[^1]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_ContextNavigationAndStopping_KeepIndependentScopesTracked(bool componentManager)
    {
        using AppContextSwitchScope switchScope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            List<string> log = [];
            Exception? callbackFailure = null;
            ScopedForm? first = null;
            ScopedForm? second = null;
            WinFormsUiScope? scopes = null;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseScopedApplicationContext((_, lifetimes) =>
                {
                    scopes = lifetimes;
                    WinFormsFormScope initial = CreateForm(lifetimes, "first");
                    first = (ScopedForm)initial.Form;
                    ApplicationContext context = new(first);
                    first.Shown += (_, _) => first.BeginInvoke(() =>
                    {
                        try
                        {
                            WinFormsFormScope next = CreateForm(lifetimes, "second");
                            second = (ScopedForm)next.Form;
                            context.MainForm = second;
                            next.Show();
                            first.Close();
                            Assert.Equal(1, first.Dependency.DisposeCount);
                            Assert.Equal(0, second.Dependency.DisposeCount);
                        }
                        catch (Exception exception)
                        {
                            callbackFailure = exception;
                        }
                        finally
                        {
                            context.ExitThread();
                        }
                    });
                    return context;
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton(new DisposalLog(log));
                    services.AddSingleton<RootDependency>();
                    services.AddScoped<Dependency>();
                }))
                .Build();
            application.Lifetime.ApplicationStopping += (_, _) =>
                Assert.Throws<InvalidOperationException>(() => scopes!.CreateForm(_ => new Form()));
            application.Run(TestContext.Current.CancellationToken);
            if (callbackFailure is not null)
            {
                ExceptionDispatchInfo.Throw(callbackFailure);
            }

            Assert.True(first!.IsDisposed);
            Assert.True(second!.IsDisposed);
            Assert.Equal(1, second.Dependency.DisposeCount);
        });
    }

    [WinFormsFact]
    public void ScopedBuilder_RequiresHostAndDefersActivationThroughUnrunDisposal()
    {
        int calls = 0;
        WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder();
        Assert.Throws<ArgumentNullException>(() => builder.UseScopedStartupForm(null!));
        Assert.Throws<ArgumentNullException>(() => builder.UseScopedApplicationContext(null!));
        builder.UseScopedStartupForm(_ =>
        {
            calls++;
            return new Form();
        });
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Throws<InvalidOperationException>(() => builder.UseStartupForm<Form>());
        Assert.Throws<InvalidOperationException>(() => builder.UseStartupFormFactory(_ => new Form()));
        using WinFormsApplication application = builder.UseHost(new HostBuilder()).Build();
        application.Dispose();
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_ScopedStartupCancellation_CleansScopesDespiteCloseVeto(bool componentManager)
    {
        using AppContextSwitchScope switchScope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            List<string> log = [];
            ScopedForm? form = null;
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseScopedStartupForm(services =>
                {
                    form = new ScopedForm(services.GetRequiredService<Dependency>(), "startup");
                    form.FormClosing += (_, e) => e.Cancel = true;
                    form.Shown += (_, _) => form.BeginInvoke(cancellation.Cancel);
                    return form;
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton(new DisposalLog(log));
                    services.AddSingleton<RootDependency>();
                    services.AddScoped<Dependency>();
                }))
                .Build();

            Assert.Throws<OperationCanceledException>(() => application.Run(cancellation.Token));
            Assert.True(form!.IsDisposed);
            Assert.Equal(1, form.Dependency.DisposeCount);
            Assert.True(application.UiCompletion.IsCompletedSuccessfully);
            Assert.Equal("host", log[^1]);
        });
    }

    [Fact]
    public void FailedContextActivation_CleansUnshownTrackedFormsAndApplicationScope()
    {
        RunOnSta(() =>
        {
            List<string> log = [];
            ScopedForm? form = null;
            Dependency? applicationDependency = null;
            InvalidOperationException expected = new("Context activation failed.");
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseScopedApplicationContext((services, scopes) =>
                {
                    applicationDependency = services.GetRequiredService<Dependency>();
                    applicationDependency.Name = "application";
                    form = (ScopedForm)CreateForm(scopes, "hidden").Form;
                    throw expected;
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton(new DisposalLog(log));
                    services.AddSingleton<RootDependency>();
                    services.AddScoped<Dependency>();
                }))
                .Build();

            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => application.Run(TestContext.Current.CancellationToken)));
            Assert.True(form!.IsDisposed);
            Assert.Equal(1, form.Dependency.DisposeCount);
            Assert.Equal(1, applicationDependency!.DisposeCount);
            Assert.Equal("host", log[^1]);
        });
    }

    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssignFailure_PreservesBorrowerAndOwningScope(bool control)
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope lifetime = CreateForm(application, "owner");
        var form = (ScopedForm)lifetime.Form;
        IComponent target = control ? form.Child : form.Worker;
        int disposed = 0;
        target.Disposed += (_, _) => disposed++;
        InvalidOperationException expected = new("Assignment failed.");

        Assert.Same(expected, Assert.Throws<InvalidOperationException>(() =>
            lifetime.Assign(target, (_, services) =>
            {
                Assert.Same(form.Dependency, services.GetRequiredService<Dependency>());
                throw expected;
            })));

        Assert.Equal(0, disposed);
        Assert.False(form.IsDisposed);
        Assert.Equal(0, form.Dependency.DisposeCount);
        lifetime.Assign(target, (_, services) => Assert.Same(form.Dependency, services.GetRequiredService<Dependency>()));
        lifetime.Dispose();
        Assert.Equal(1, disposed);
        Assert.Equal(1, form.Dependency.DisposeCount);
    }

    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void BorrowerDisposal_DoesNotReleaseSharedFormServices(bool control)
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope lifetime = CreateForm(application, "owner");
        var form = (ScopedForm)lifetime.Form;
        BorrowingControl nested = new();
        form.Child.Controls.Add(nested);
        lifetime.Assign(nested, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>());
        lifetime.Assign(form.Worker, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>());
        Assert.Same(form.Dependency, nested.Dependency);
        Assert.Same(form.Dependency, form.Worker.Dependency);

        if (control)
        {
            form.Child.Dispose();
            Assert.True(nested.IsDisposed);
            Assert.True(nested.AliveDuringDispose);
        }
        else
        {
            form.Worker.Dispose();
            Assert.True(form.Worker.AliveDuringDispose);
        }

        Assert.False(form.IsDisposed);
        Assert.Equal(0, form.Dependency.DisposeCount);
        lifetime.Assign(form, (_, services) => Assert.Same(form.Dependency, services.GetRequiredService<Dependency>()));
        lifetime.Dispose();
        Assert.Equal(1, form.Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void NestedDisposalFailures_ReleaseOtherScopesAndReportEveryFailureOnce()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        Dependency? applicationDependency = null;
        using ApplicationContext context = application.CreateContext((services, _) =>
        {
            applicationDependency = services.GetRequiredService<Dependency>();
            applicationDependency.Name = "application";

            return new ApplicationContext();
        });
        WinFormsFormScope parent = CreateForm(application, "parent");
        WinFormsFormScope child = CreateForm(application, "child", parent);
        WinFormsFormScope grandchild = CreateForm(application, "grandchild", child);
        WinFormsFormScope sibling = CreateForm(application, "sibling", parent);
        var parentForm = (ScopedForm)parent.Form;
        var childForm = (ScopedForm)child.Form;
        InvalidOperationException childFailure = new("Child service cleanup failed.");
        InvalidOperationException parentFailure = new("Parent service cleanup failed.");
        InvalidOperationException applicationFailure = new("Application service cleanup failed.");
        childForm.Dependency.DisposeFailure = childFailure;
        parentForm.Dependency.DisposeFailure = parentFailure;
        applicationDependency!.DisposeFailure = applicationFailure;

        AggregateException failures = Assert.Throws<AggregateException>(application.Dispose).Flatten();

        Assert.Equal(3, failures.InnerExceptions.Count);
        Assert.Contains(childFailure, failures.InnerExceptions);
        Assert.Contains(parentFailure, failures.InnerExceptions);
        Assert.Contains(applicationFailure, failures.InnerExceptions);
        foreach (WinFormsFormScope lifetime in new[] { parent, child, grandchild, sibling })
        {
            Assert.True(lifetime.Form.IsDisposed);
            Assert.Null(lifetime.Form.RuntimeDispose);
            Assert.Equal(1, ((ScopedForm)lifetime.Form).Dependency.DisposeCount);
        }

        Assert.Equal(1, applicationDependency.DisposeCount);
        Assert.True(log.IndexOf("grandchild service") < log.IndexOf("child service"));
        Assert.True(log.IndexOf("child service") < log.IndexOf("parent service"));
        Assert.True(log.IndexOf("sibling service") < log.IndexOf("parent service"));
        Assert.True(log.IndexOf("parent service") < log.IndexOf("application service"));
        Assert.False(provider.GetRequiredService<RootDependency>().Disposed);
        application.Dispose();
        Assert.Equal(1, childForm.Dependency.DisposeCount);
        Assert.Equal(1, parentForm.Dependency.DisposeCount);
        Assert.Equal(1, applicationDependency.DisposeCount);
    }

    [WinFormsFact]
    public void DisposeDuringFactory_RetainsApplicationServicesUntilUnacceptedUiIsCleaned()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        Dependency? applicationDependency = null;
        using ApplicationContext context = application.CreateContext((services, _) =>
        {
            applicationDependency = services.GetRequiredService<Dependency>();
            applicationDependency.Name = "application";

            return new ApplicationContext();
        });
        ScopedForm? abandoned = null;

        Assert.Throws<ObjectDisposedException>(() => application.CreateForm(services =>
        {
            application.Dispose();
            Assert.Equal(0, applicationDependency!.DisposeCount);
            abandoned = new ScopedForm(services.GetRequiredService<Dependency>(), "abandoned");

            return abandoned;
        }));

        Assert.NotNull(abandoned);
        Assert.True(abandoned.IsDisposed);
        Assert.Equal(1, abandoned.Dependency.DisposeCount);
        Assert.Equal(1, applicationDependency!.DisposeCount);
        Assert.Equal(["abandoned UI", "abandoned service", "application service"], log);
    }

    [WinFormsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidFormActivation_CleansReturnedUiAndLeavesCoordinatorUsable(bool visible)
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        ScopedForm? invalid = null;

        Assert.Throws<InvalidOperationException>(() => application.CreateForm(services =>
        {
            invalid = new ScopedForm(services.GetRequiredService<Dependency>(), "invalid");
            if (visible)
            {
                invalid.Show();
            }
            else
            {
                invalid.TopLevel = false;
            }

            return invalid;
        }));

        Assert.NotNull(invalid);
        Assert.True(invalid.IsDisposed);
        Assert.Equal(1, invalid.Dependency.DisposeCount);
        using WinFormsFormScope valid = CreateForm(application, "valid");
        Assert.False(valid.Form.IsDisposed);
        Assert.Equal(0, ((ScopedForm)valid.Form).Dependency.DisposeCount);
    }

    [WinFormsFact]
    public void InheritedFormDisposal_KeepsServicesAliveThroughDerivedAndBaseCleanup()
    {
        List<string> log = [];
        using ServiceProvider provider = CreateProvider(log);
        using WinFormsUiScope application = new(provider);
        WinFormsFormScope lifetime = application.CreateForm(services =>
            new DerivedScopedForm(services.GetRequiredService<Dependency>()));
        var form = (DerivedScopedForm)lifetime.Form;
        lifetime.Assign(form.Child, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>());
        lifetime.Assign(form.Worker, static (target, services) => target.Dependency = services.GetRequiredService<Dependency>());

        form.Dispose();

        Assert.True(form.AliveDuringDerivedDispose);
        Assert.True(form.Child.AliveDuringDispose);
        Assert.True(form.Worker.AliveDuringDispose);
        Assert.Equal(1, form.Dependency.DisposeCount);
        Assert.Equal(["inherited UI", "inherited service"], log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_ConstructorFailureReleasesScopeBeforeHostWithoutServiceFreeFallback(bool componentManager)
    {
        using AppContextSwitchScope switchScope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            List<string> log = [];
            Dependency? dependency = null;
            InvalidOperationException expected = new("Form constructor failed.");
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseScopedStartupForm(services =>
                {
                    dependency = services.GetRequiredService<Dependency>();
                    dependency.Name = "startup";

                    return new ConstructorFailureForm(dependency, expected);
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton(new DisposalLog(log));
                    services.AddSingleton<RootDependency>();
                    services.AddScoped<Dependency>();
                }))
                .Build();

            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => application.Run(TestContext.Current.CancellationToken)));
            Assert.NotNull(dependency);
            Assert.Equal(1, dependency.DisposeCount);
            Assert.True(application.UiCompletion.IsCompletedSuccessfully);
            Assert.Equal(["startup service", "host"], log);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_ModalDescendantCleanupFailure_PreservesOwnerAndAllowsFurtherActivation(bool componentManager)
    {
        using AppContextSwitchScope switchScope = new("Switch.System.Windows.Forms.EnableMsoComponentManager", componentManager);
        RunOnSta(() =>
        {
            List<string> log = [];
            Exception? callbackFailure = null;
            using WinFormsApplication application = WinFormsApplication.CreateBuilder()
                .UseScopedApplicationContext((_, scopes) =>
                {
                    WinFormsFormScope owner = CreateForm(scopes, "owner");
                    var main = (ScopedForm)owner.Form;
                    main.Shown += (_, _) => main.BeginInvoke(() =>
                    {
                        try
                        {
                            WinFormsFormScope modal = CreateForm(scopes, "modal", owner);
                            WinFormsFormScope child = CreateForm(scopes, "child", modal);
                            var dialog = (ScopedForm)modal.Form;
                            var childForm = (ScopedForm)child.Form;
                            InvalidOperationException expected = new("Modal descendant cleanup failed.");
                            childForm.Dependency.DisposeFailure = expected;
                            dialog.Shown += (_, _) => dialog.BeginInvoke(() => dialog.DialogResult = DialogResult.OK);

                            Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => modal.ShowDialog()));
                            Assert.True(dialog.IsDisposed);
                            Assert.True(childForm.IsDisposed);
                            Assert.Equal(1, dialog.Dependency.DisposeCount);
                            Assert.Equal(1, childForm.Dependency.DisposeCount);
                            Assert.False(main.IsDisposed);
                            Assert.True(main.Enabled);
                            Assert.Equal(0, main.Dependency.DisposeCount);
                            using WinFormsFormScope next = CreateForm(scopes, "next", owner);
                            next.Assign(next.Form, (_, services) =>
                                Assert.NotSame(main.Dependency, services.GetRequiredService<Dependency>()));
                        }
                        catch (Exception exception)
                        {
                            callbackFailure = exception;
                        }
                        finally
                        {
                            main.Close();
                        }
                    });

                    return new ApplicationContext(main);
                })
                .UseHost(new HostBuilder().ConfigureServices((_, services) =>
                {
                    services.AddSingleton(new DisposalLog(log));
                    services.AddSingleton<RootDependency>();
                    services.AddScoped<Dependency>();
                }))
                .Build();

            application.Run(TestContext.Current.CancellationToken);
            if (callbackFailure is not null)
            {
                ExceptionDispatchInfo.Throw(callbackFailure);
            }

            Assert.True(log.IndexOf("child service") < log.IndexOf("modal service"));
            Assert.True(log.IndexOf("modal service") < log.IndexOf("owner service"));
            Assert.Equal("host", log[^1]);
        });
    }

    private static ServiceProvider CreateProvider(List<string> log)
        => new ServiceCollection()
            .AddSingleton(new DisposalLog(log))
            .AddSingleton<RootDependency>()
            .AddScoped<Dependency>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private static WinFormsFormScope CreateForm(WinFormsUiScope application, string name, WinFormsFormScope? owner = null)
        => application.CreateForm(services => new ScopedForm(services.GetRequiredService<Dependency>(), name), owner);

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The scoped application did not finish.");
        failure?.Throw();
    }

    /// <summary>
    ///  Shares a deterministic, single-thread-at-a-time disposal trace.
    /// </summary>
    private sealed class DisposalLog(List<string> entries)
    {
        internal List<string> Entries { get; } = entries;
    }

    /// <summary>
    ///  Records disposal of the host-owned singleton after all UI scope cleanup.
    /// </summary>
    private sealed class RootDependency(DisposalLog log) : IDisposable
    {
        internal bool Disposed { get; private set; }

        public void Dispose()
        {
            Disposed = true;
            log.Entries.Add("host");
        }
    }

    /// <summary>
    ///  Provides identity, ordering, thread-affinity, and failure observations for a real scoped service.
    /// </summary>
    private sealed class Dependency(DisposalLog log, RootDependency root) : IDisposable
    {
        internal string Name { get; set; } = "unnamed";

        internal int DisposeCount { get; private set; }

        internal int DisposeThread { get; private set; }

        internal Exception? DisposeFailure { get; set; }

        internal void LogUiDisposal()
        {
            Assert.Equal(0, DisposeCount);
            Assert.False(root.Disposed);
            log.Entries.Add($"{Name} UI");
        }

        public void Dispose()
        {
            DisposeCount++;
            DisposeThread = Environment.CurrentManagedThreadId;
            Assert.False(root.Disposed);
            log.Entries.Add($"{Name} service");
            if (DisposeFailure is not null)
            {
                throw DisposeFailure;
            }
        }
    }

    /// <summary>
    ///  Performs derived cleanup before base disposal and owns its service-free child graph.
    /// </summary>
    private class ScopedForm : Form
    {
        private readonly Container _components = new();

        internal ScopedForm(Dependency dependency, string name)
        {
            Dependency = dependency;
            dependency.Name = name;
            Controls.Add(Child);
            _components.Add(Worker);
        }

        internal Dependency Dependency { get; }

        internal BorrowingControl Child { get; } = new();

        internal BorrowingComponent Worker { get; } = new();

        internal void Recreate() => RecreateHandle();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                Dependency.LogUiDisposal();
                _components.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    ///  Exercises service-dependent cleanup across an opt-in form's inheritance chain.
    /// </summary>
    private sealed class DerivedScopedForm(Dependency dependency) : ScopedForm(dependency, "inherited")
    {
        internal bool AliveDuringDerivedDispose { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                AliveDuringDerivedDispose = Dependency.DisposeCount == 0;
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    ///  Offers service-free construction but fails inside the explicitly selected typed constructor.
    /// </summary>
    private sealed class ConstructorFailureForm : Form
    {
        public ConstructorFailureForm()
        {
        }

        internal ConstructorFailureForm(Dependency dependency, Exception failure)
        {
            Assert.Equal(0, dependency.DisposeCount);
            throw failure;
        }
    }

    /// <summary>
    ///  Uses a borrowed dependency while releasing control resources.
    /// </summary>
    private sealed class BorrowingControl : UserControl
    {
        internal Dependency? Dependency { get; set; }

        internal bool AliveDuringDispose { get; private set; }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                AliveDuringDispose = Dependency?.DisposeCount == 0;
            }
        }
    }

    /// <summary>
    ///  Uses its form's borrowed dependency without owning or disposing it.
    /// </summary>
    private sealed class BorrowingComponent : Component
    {
        internal Dependency? Dependency { get; set; }

        internal bool AliveDuringDispose { get; private set; }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                AliveDuringDispose = Dependency?.DisposeCount == 0;
            }
        }
    }

    /// <summary>
    ///  Throws before base disposal to exercise the lifetime owner's failure fallback.
    /// </summary>
    private sealed class ThrowingForm : Form
    {
        internal InvalidOperationException Failure { get; } = new("Derived disposal failed.");

        internal bool ThrowOnDispose { get; set; } = true;

        internal int FailedDisposeAttempts { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing && ThrowOnDispose)
            {
                FailedDisposeAttempts++;
                throw Failure;
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    ///  Demonstrates an unsupported async-only dependency without holding external resources.
    /// </summary>
    private sealed class AsyncDependency : IAsyncDisposable
    {
        public AsyncDependency()
        {
        }

        internal int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///  Fails form-scope creation after successfully providing an application scope.
    /// </summary>
    private sealed class FailingScopeFactory : IServiceProvider, IServiceScopeFactory
    {
        private int _calls;

        internal InvalidOperationException Failure { get; } = new("Scope creation failed.");

        internal StubScope ApplicationScope { get; } = new();

        public object? GetService(Type serviceType)
            => serviceType == typeof(IServiceScopeFactory) ? this : null;

        public IServiceScope CreateScope()
            => ++_calls == 1 ? ApplicationScope : throw Failure;
    }

    /// <summary>
    ///  Records application-scope disposal when subsequent form-scope creation fails.
    /// </summary>
    private sealed class StubScope : IServiceScope
    {
        internal bool Disposed { get; private set; }

        public IServiceProvider ServiceProvider
            => throw new InvalidOperationException("No services should be resolved in this test.");

        public void Dispose() => Disposed = true;
    }
}
