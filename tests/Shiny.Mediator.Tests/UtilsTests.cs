using Microsoft.Extensions.Configuration;

namespace Shiny.Mediator.Tests
{
    public class UtilsTests
    {
        [Theory]
        [InlineData(true, true, true, true, true, "contractspecific")]
        [InlineData(false, true, true, true, true, "handlerspecific")]
        [InlineData(false, true, false, true, true, "contractall")]
        [InlineData(false, false, false, true, true, "handlerall")]
        [InlineData(false, false, false, false, true, "all")]
        [InlineData(false, false, false, false, false, null)]
        public void Configuration_ProperOrdering(
            bool contractSpecific, 
            bool contractAll, 
            bool handlerSpecific,
            bool allHandler, 
            bool all, 
            string expectedValue
        )
        {
            var config = new ConfigurationManager();

            if (contractSpecific)
                config["Mediator:Tests:MyContracts.ContractType"] = "contractspecific";
            if (contractAll)
                config["Mediator:Tests:MyContracts.*"] = "contractall";
            if (handlerSpecific)
                config["Mediator:Tests:MyHandlers.HandlerType"] = "handlerspecific";
            if (allHandler)
                config["Mediator:Tests:MyHandlers.*"] = "handlerall";
            if (all)
                config["Mediator:Tests:*"] = "all";

            var section = Utils.GetHandlerSection(
                config, 
                "Tests", 
                new MyContracts.ContractType(),
                new MyHandlers.HandlerType()
            );
            if (expectedValue == null)
            {
                section.ShouldBeNull();
            }
            else
            {
                section.ShouldNotBeNull("Section not found");
                section.Value.ShouldBe(expectedValue);
            }
        }


        [Fact]
        public void Configuration_SecondLookup_DoesNotWalkTheProvidersAgain()
        {
            var source = new CountingSource { ["Mediator:Tests:*"] = "all" };
            var config = new ConfigurationBuilder().Add(source).Build();

            Find(config)!.Value.ShouldBe("all");
            var walks = source.Walks;
            Find(config)!.Value.ShouldBe("all");

            source.Walks.ShouldBe(walks);
        }


        [Fact]
        public void Configuration_ChangedValue_IsReadAtOnce()
        {
            var config = new ConfigurationManager();
            config["Mediator:Tests:*"] = "first";
            Find(config)!.Value.ShouldBe("first");

            config["Mediator:Tests:*"] = "second";

            Find(config)!.Value.ShouldBe("second");
        }


        [Fact]
        public void Configuration_SourceAddedLater_IsFound()
        {
            var config = new ConfigurationManager();
            Find(config).ShouldBeNull();

            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Mediator:Tests:MyContracts.*"] = "later" });

            Find(config)!.Value.ShouldBe("later");
        }


        [Fact]
        public void Configuration_ReloadWithNewName_IsFound()
        {
            var source = new CountingSource { ["Mediator:Tests:*"] = "all" };
            var config = new ConfigurationBuilder().Add(source).Build();
            Find(config)!.Value.ShouldBe("all");

            source["Mediator:Tests:MyContracts.ContractType"] = "reloaded";
            config.Reload();

            Find(config)!.Value.ShouldBe("reloaded");
        }


        [Fact]
        public async Task Configuration_LookupsDuringReloads_NeverFailAndEndUpToDate()
        {
            var source = new CountingSource { ["Mediator:Tests:*"] = "all" };
            var config = new ConfigurationBuilder().Add(source).Build();
            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                    Find(config)!.Value.ShouldNotBeNull();
            })).ToArray();

            for (var i = 0; i < 200; i++)
                config.Reload();
            source["Mediator:Tests:MyContracts.ContractType"] = "last";
            config.Reload();
            stop.Cancel();
            await Task.WhenAll(readers);

            Find(config)!.Value.ShouldBe("last");
        }


        static IConfigurationSection? Find(IConfiguration config)
            => Utils.GetHandlerSection(config, "Tests", new MyContracts.ContractType(), new MyHandlers.HandlerType());


        sealed class CountingSource : Dictionary<string, string?>, IConfigurationSource
        {
            public int Walks { get; private set; }

            public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(this);

            sealed class Provider : ConfigurationProvider
            {
                readonly CountingSource source;

                public Provider(CountingSource source) => this.source = source;

                public override void Load()
                    => this.Data = new Dictionary<string, string?>(this.source, StringComparer.OrdinalIgnoreCase);

                public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath)
                {
                    this.source.Walks++;
                    return base.GetChildKeys(earlierKeys, parentPath);
                }
            }
        }
    }
    
    
}

namespace MyHandlers
{
    class HandlerType {}
}

namespace MyContracts
{
    class ContractType {}
}