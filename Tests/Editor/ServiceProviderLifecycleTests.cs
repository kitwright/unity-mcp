// Copyright (C) KitWright. Licensed under MIT.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using KitWright.Editor.DI;
using NUnit.Framework;

namespace KitWright.Editor
{
    public sealed class ServiceProviderLifecycleTests
    {
        [Test]
        public void Dispose_DisposesServicesInReverseCreationOrder()
        {
            var disposeEvents = new List<string>();
            var services = new ServiceCollection();
            services.AddSingleton<FirstDisposable>(_ => new FirstDisposable(disposeEvents));
            services.AddSingleton<SecondDisposable>(_ => new SecondDisposable(disposeEvents));

            using (var provider = services.BuildServiceProvider())
            {
                provider.GetService(typeof(FirstDisposable));
                provider.GetService(typeof(SecondDisposable));
            }

            CollectionAssert.AreEqual(new[] { "second", "first" }, disposeEvents);
        }

        // MCPServerService.Dispose waits for the registry publish, and a publish that fails logs through the
        // container. The wait is bounded, so a container that holds its lock fails here instead of hanging the run.
        [Test]
        public void Dispose_LetsAServiceWaitForAThreadThatAsksTheContainer()
        {
            ServiceProvider provider = null;
            var answered = false;
            var services = new ServiceCollection();
            services.AddSingleton<OnDispose>(_ => new OnDispose(() =>
                answered = Task.Run(() => provider.GetService(typeof(OnDispose))).Wait(2000)));
            provider = services.BuildServiceProvider();
            provider.GetService(typeof(OnDispose));

            provider.Dispose();

            Assert.IsTrue(answered, "The other thread was still waiting for the container while Dispose waited for it.");
        }

        [Test]
        public void Dispose_MakesNoServiceAfterwards()
        {
            var made = 0;
            var services = new ServiceCollection();
            services.AddSingleton<OnDispose>(_ => new OnDispose(() => { }));
            services.AddSingleton<object>(_ => { made++; return new object(); });
            var provider = services.BuildServiceProvider();
            var existing = provider.GetService(typeof(OnDispose));

            provider.Dispose();

            Assert.AreSame(existing, provider.GetService(typeof(OnDispose)));
            Assert.IsNull(provider.GetService(typeof(object)));
            Assert.AreEqual(0, made);
        }

        private sealed class OnDispose : IDisposable
        {
            private readonly Action _action;

            public OnDispose(Action action)
            {
                _action = action;
            }

            public void Dispose()
            {
                _action();
            }
        }

        private sealed class FirstDisposable : IDisposable
        {
            private readonly List<string> _events;

            public FirstDisposable(List<string> events)
            {
                _events = events;
            }

            public void Dispose()
            {
                _events.Add("first");
            }
        }

        private sealed class SecondDisposable : IDisposable
        {
            private readonly List<string> _events;

            public SecondDisposable(List<string> events)
            {
                _events = events;
            }

            public void Dispose()
            {
                _events.Add("second");
            }
        }
    }
}
