// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1210 // Using directives should be ordered alphabetically by namespace

global using Arc.Collections;
global using Arc.Crypto;
global using Arc.Threading;
global using Arc.Unit;
global using Tinyhand;
global using ValueLink;
using CrystalData.Storage;
using CrystalData.UserInterface;
using Microsoft.Extensions.DependencyInjection;

namespace CrystalData;

/// <summary>
/// The entry point of CrystalData. Use <see cref="Builder"/> to register the data and to build the DI container.
/// </summary>
public class CrystalUnit
{
    #region Builder

    /// <summary>
    /// Registers crystals, options, a journal, and services, and builds the DI container.
    /// </summary>
    /// <remarks>
    /// 1. Register the data with <see cref="ConfigureCrystal(Action{ICrystalConfigurationContext})"/>, and other services with <see cref="Configure(Action{IUnitConfigurationContext})"/>.<br/>
    /// 2. Call <c>Build(args)</c> once. The DI container is <c>product.Context.ServiceProvider</c>.<br/>
    /// 3. Get <see cref="CrystalControl"/> from the container, and call <see cref="CrystalControl.PrepareAndLoad(bool, bool)"/>.<br/>
    /// To add CrystalData to another <c>UnitBuilder</c>, pass this builder to its <c>AddBuilder()</c> method.
    /// </remarks>
    /// <example>
    /// <code>
    /// var product = new CrystalUnit.Builder()
    ///     .Configure(context =&gt; context.AddSingleton&lt;MyService&gt;())
    ///     .ConfigureCrystal(context =&gt;
    ///     {
    ///         context.AddCrystal&lt;AppData&gt;(new CrystalConfiguration(new LocalFileConfiguration("Data/App.th")));
    ///     })
    ///     .Build(args);
    ///
    /// var control = product.Context.ServiceProvider.GetRequiredService&lt;CrystalControl&gt;();
    /// var result = await control.PrepareAndLoad(useQuery: false);
    /// </code>
    /// </example>
    public class Builder : UnitBuilder<Product>
    {
        // Builder class for customizing dependencies.

        /// <summary>
        /// Initializes a new instance of the <see cref="Builder"/> class, and registers the services of CrystalData.
        /// </summary>
        public Builder()
            : base()
        {
            this.PreConfigure(context =>
            {
                this.LoadStrings();
            });

            this.Configure(context =>
            {
                // Main services
                context.AddSingleton<CrystalUnit>();
                context.AddSingleton<CrystalControlConfiguration>();
                context.AddSingleton<CrystalOptions>();
                context.AddSingleton<CrystalControl>();
                context.AddTransient<StorageControl>();
                context.AddTransient<StorageMap>();
                context.AddSingleton<IStorageKey, StorageKey>();
                context.TryAddSingleton<ICrystalDataQuery, CrystalDataQueryDefault>();

                var crystalContext = context.GetCustomContext<CrystalUnitContext>();
                foreach (var x in this.crystalActions)
                {
                    x(crystalContext);
                }

                foreach (var x in this.crystalActions2)
                {
                    x(context, crystalContext);
                }
            });
        }

        /// <summary>
        /// Adds a delegate that is called before the configuration, for example to set the data directory of the unit.
        /// </summary>
        /// <param name="delegate">The delegate.</param>
        /// <returns>This builder, so that calls can be chained.</returns>
        public new Builder PreConfigure(Action<IUnitPreConfigurationContext> @delegate)
        {
            base.PreConfigure(@delegate);
            return this;
        }

        /// <summary>
        /// Adds a delegate that registers services and the log outputs.
        /// </summary>
        /// <param name="delegate">The delegate.</param>
        /// <returns>This builder, so that calls can be chained.</returns>
        /// <remarks>
        /// To decide what happens if data cannot be loaded, register your own query here: <c>context.AddSingleton&lt;ICrystalDataQuery, MyQuery&gt;()</c>.
        /// </remarks>
        public new Builder Configure(Action<IUnitConfigurationContext> @delegate)
        {
            base.Configure(@delegate);
            return this;
        }

        /// <summary>
        /// Adds a delegate that is called after all services have been registered, for example to change options.
        /// </summary>
        /// <param name="delegate">The delegate.</param>
        /// <returns>This builder, so that calls can be chained.</returns>
        public new Builder PostConfigure(Action<IUnitPostConfigurationContext> @delegate)
        {
            base.PostConfigure(@delegate);
            return this;
        }

        /// <summary>
        /// Adds a delegate that registers crystals, sets <see cref="CrystalOptions"/>, or sets the journal.
        /// </summary>
        /// <param name="delegate">The delegate. It is called while the container is built.</param>
        /// <returns>This builder, so that calls can be chained.</returns>
        public Builder ConfigureCrystal(Action<ICrystalConfigurationContext> @delegate)
        {
            this.crystalActions.Add(@delegate);
            return this;
        }

        /// <summary>
        /// Adds a delegate that registers crystals and services together.
        /// </summary>
        /// <param name="delegate">The delegate. It is called while the container is built, after the delegates with one parameter.</param>
        /// <returns>This builder, so that calls can be chained.</returns>
        public Builder ConfigureCrystal(Action<IUnitConfigurationContext, ICrystalConfigurationContext> @delegate)
        {
            this.crystalActions2.Add(@delegate);
            return this;
        }

        private void LoadStrings()
        {// Load strings
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            try
            {
                HashedString.LoadAssembly(null, asm, "UserInterface.Strings.strings-en.tinyhand");
                HashedString.LoadAssembly("ja", asm, "UserInterface.Strings.strings-ja.tinyhand");
            }
            catch
            {
            }
        }

        private List<Action<ICrystalConfigurationContext>> crystalActions = new();
        private List<Action<IUnitConfigurationContext, ICrystalConfigurationContext>> crystalActions2 = new();
    }

    #endregion

    #region Product

    /// <summary>
    /// The result of <see cref="Builder"/>. The DI container is <c>Context.ServiceProvider</c>.
    /// </summary>
    public class Product : UnitProduct
    {
        // Unit class for customizing behaviors.

        /// <summary>
        /// Initializes a new instance of the <see cref="Product"/> class. It is called by the builder.
        /// </summary>
        /// <param name="context">The context of the unit.</param>
        public Product(UnitContext context)
            : base(context)
        {
        }
    }

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="CrystalUnit"/> class. It is called by the DI container.
    /// </summary>
    /// <param name="unitContext">The context of the unit.</param>
    public CrystalUnit(UnitContext unitContext)
    {
        this.unitContext = unitContext;
    }

    /// <summary>
    /// Gets a value indicating whether the integrality is exalted. It is always <see langword="true"/>, and has no effect.
    /// </summary>
    public bool ExaltationOfIntegrality { get; } = true; // ZenItz by Baxter.

    private readonly UnitContext unitContext;
}
