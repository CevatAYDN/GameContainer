using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nexus.Core.Services;
using NUnit.Framework;

namespace Nexus.Editor.Tests
{
    /// <summary>An adapter that only implements the base contracts (no outcome, readiness, consent or store-info capability).</summary>
    internal sealed class BoolOnlyAdAdapter : IAdNetworkAdapter
    {
        public bool Ready = true;
        public bool RewardResult = true;
        public int RewardedShows;
        public void Initialize(Action onInitialized) => onInitialized?.Invoke();
        public bool IsInterstitialReady(string placement) => Ready;
        public void ShowInterstitial(string placement, Action onClosed) => onClosed?.Invoke();
        public bool IsRewardedReady(string placement) => Ready;
        public void ShowRewarded(string placement, Action<bool> onCompleted) { RewardedShows++; onCompleted?.Invoke(RewardResult); }
        public void ShowBanner(string placement, string position) { }
        public void HideBanner() { }
    }

    internal sealed class PricedStoreAdapter : IIapStoreAdapter, IIapStoreInfoAdapter
    {
        public bool IsAvailable => true;
        public bool OwnershipKnown { get; set; } = true;
        public readonly HashSet<string> Owned = new HashSet<string>();
        public event Action Changed;
        public void RaiseChanged() => Changed?.Invoke();
        public string GetLocalizedPrice(string productId) => productId == "pass" ? "19,99 TL" : null;
        public void Initialize(List<ProductDefinition> products, Action<bool> onInitialized) => onInitialized?.Invoke(true);
        public void Purchase(string productId, Action<bool, string> onComplete) => onComplete?.Invoke(false, "user_cancelled");
        public void Restore(Action<bool> onComplete) => onComplete?.Invoke(true);
        public bool IsOwned(string productId) => Owned.Contains(productId);
    }

    /// <summary>A store whose start answers later, as Unity IAP's connect and product fetch do (#467).</summary>
    internal sealed class DeferredStoreAdapter : IIapStoreAdapter
    {
        public int Initializes;
        public Action<bool> Answer;
        public void Initialize(List<ProductDefinition> products, Action<bool> onInitialized) { Initializes++; Answer = onInitialized; }
        public void Purchase(string productId, Action<bool, string> onComplete) => onComplete?.Invoke(false, "unavailable");
        public void Restore(Action<bool> onComplete) => onComplete?.Invoke(false);
        public bool IsOwned(string productId) => false;
    }

    /// <summary>
    /// The contract a shipped game needed from the monetization services: structured outcomes, readiness
    /// and store-change events, localized prices and privacy options, each degrading predictably for
    /// adapters that lack the capability.
    /// </summary>
    public sealed class MonetizationContractTests
    {
        [Test]
        public async Task RewardedOutcome_IsNotReadyWithoutCallingTheAdapter()
        {
            using var ads = new AdService();
            await ads.InitializeAsync(default);
            var adapter = new BoolOnlyAdAdapter { Ready = false };
            ads.SetNetworkAdapter(adapter);

            AdOutcome? outcome = null;
            ads.RequestReward("default", o => outcome = o);

            Assert.That(outcome, Is.EqualTo(AdOutcome.NotReady));
            Assert.AreEqual(0, adapter.RewardedShows);
        }

        [Test]
        public async Task MockAdapter_EveryPlacementIsReadyUntilOverridden()
        {
            using var ads = new AdService();
            await ads.InitializeAsync(default);
            var mock = new MockAdNetworkAdapter();
            ads.SetNetworkAdapter(mock);

            Assert.IsTrue(ads.IsRewardedAvailable("level_end"), "placements are labels, as in the shipped AdMob adapter");
            Assert.IsTrue(ads.IsInterstitialAvailable("level_end"));
            AdOutcome? outcome = null;
            ads.RequestReward("level_end", o => outcome = o);
            Assert.That(outcome, Is.EqualTo(AdOutcome.Rewarded));

            mock.SetRewardedReady("level_end", false);
            Assert.IsFalse(ads.IsRewardedAvailable("level_end"), "an explicit override still wins");
            Assert.IsTrue(ads.IsRewardedAvailable("default"), "an override is per placement");
        }

        [Test]
        public async Task RewardedOutcome_MapsBoolOnlyAdapters()
        {
            using var ads = new AdService();
            await ads.InitializeAsync(default);
            var adapter = new BoolOnlyAdAdapter { RewardResult = false };
            ads.SetNetworkAdapter(adapter);

            AdOutcome? outcome = null;
            ads.RequestReward("default", o => outcome = o);
            Assert.That(outcome, Is.EqualTo(AdOutcome.Closed), "false from a bool adapter means closed without reward");

            adapter.RewardResult = true;
            ads.RequestReward("default", o => outcome = o);
            Assert.That(outcome, Is.EqualTo(AdOutcome.Rewarded));
        }

        [Test]
        public async Task ReadyChanged_FollowsTheAdapter()
        {
            using var ads = new AdService();
            await ads.InitializeAsync(default);
            int raised = 0;
            ads.ReadyChanged += () => raised++;
            var mock = new MockAdNetworkAdapter();

            ads.SetNetworkAdapter(mock);
            int afterSet = raised;
            mock.SetRewardedReady("bonus", true);

            Assert.That(afterSet, Is.GreaterThan(0), "setting and initializing an adapter changes readiness");
            Assert.That(raised, Is.GreaterThan(afterSet), "the adapter's own readiness changes are forwarded");
        }

        [Test]
        public async Task PrivacyOptions_DegradeWithoutConsentCapability()
        {
            using var ads = new AdService();
            await ads.InitializeAsync(default);
            ads.SetNetworkAdapter(new BoolOnlyAdAdapter());
            bool closed = false;

            ads.ShowPrivacyOptions(() => closed = true);

            Assert.That(ads.PrivacyOptionsRequired, Is.False);
            Assert.That(closed, Is.True, "the callback completes immediately when there is nothing to show");

            var mock = new MockAdNetworkAdapter { PrivacyOptionsRequired = true };
            ads.SetNetworkAdapter(mock);
            ads.ShowPrivacyOptions();
            Assert.That(ads.PrivacyOptionsRequired, Is.True);
            Assert.That(mock.PrivacyOptionsShown, Is.EqualTo(1));
        }

        [Test]
        public async Task LocalizedPrice_PrefersTheStoreOverTheCatalog()
        {
            using var iap = new IapService();
            await iap.InitializeAsync(default);
            iap.RegisterProducts(new ProductDefinition { Id = "pass", PriceString = "$1.99" }, new ProductDefinition { Id = "coins", PriceString = "$0.99" });

            Assert.That(iap.GetLocalizedPrice("pass"), Is.EqualTo("$1.99"), "catalog price without a store");
            iap.SetStoreAdapter(new PricedStoreAdapter());
            Assert.That(iap.GetLocalizedPrice("pass"), Is.EqualTo("19,99 TL"), "the store's localized price wins");
            Assert.That(iap.GetLocalizedPrice("coins"), Is.EqualTo("$0.99"), "catalog price when the store has no answer");
            Assert.That(iap.GetLocalizedPrice("unknown"), Is.Null);
        }

        [Test]
        public async Task PurchaseOutcome_ABoolOnlyStoresRefusalIsFailed()
        {
            using var iap = new IapService();
            await iap.InitializeAsync(default);
            iap.RegisterProducts(new ProductDefinition { Id = "pass", PriceString = "$1.99" });

            iap.SetStoreAdapter(new PricedStoreAdapter());
            PurchaseOutcome? outcome = null;
            iap.Purchase("pass", o => outcome = o);
            Assert.That(outcome, Is.EqualTo(PurchaseOutcome.Failed));
        }

        [Test]
        public async Task StoreChanged_FollowsTheAdapter()
        {
            using var iap = new IapService();
            await iap.InitializeAsync(default);
            int raised = 0;
            iap.StoreChanged += () => raised++;
            var store = new PricedStoreAdapter();

            iap.SetStoreAdapter(store);
            store.RaiseChanged();

            Assert.That(raised, Is.EqualTo(1));
            Assert.That(iap.IsStoreAvailable, Is.True);
        }

        // #467: between SetStoreAdapter and the store's answer IsStoreAvailable is false, and nothing told a game the store was
        // still starting, so its purchase row showed "unavailable" while Unity IAP connected and fetched products.
        [Test]
        public void IsStoreStarting_UntilTheStoreAnswers_ThenStoreChangedFires()
        {
            using var iap = new IapService();
            int raised = 0;
            iap.StoreChanged += () => raised++;
            var store = new DeferredStoreAdapter();

            iap.SetStoreAdapter(store);
            Assert.That(iap.IsStoreStarting, Is.True);

            store.Answer(false);
            Assert.That(iap.IsStoreStarting, Is.False);
            Assert.That(raised, Is.EqualTo(1), "a failed start is a store change the game can show");
            Assert.That(iap.IsStoreAvailable, Is.False);
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Warning, "[IapService] Store adapter initialized: False");
        }

        // #467: the adapter answers false to a second Initialize during its connect, so the service logged a failure that was not one
        [Test]
        public void SameAdapterAgainWhileStarting_DoesNotStartItAgain()
        {
            using var iap = new IapService();
            var store = new DeferredStoreAdapter();

            iap.SetStoreAdapter(store);
            iap.SetStoreAdapter(store);
            Assert.That(store.Initializes, Is.EqualTo(1));

            store.Answer(true);
            Assert.That(iap.IsStoreStarting, Is.False);
            iap.SetStoreAdapter(store);
            Assert.That(store.Initializes, Is.EqualTo(2), "a started store set again starts again, as before");
        }

        // #467 review: an Initialize that threw left the start running for ever, so setting the same store again did nothing
        [Test]
        public void AStoreWhoseStartThrows_IsNotLeftStarting_AndCanBeStartedAgain()
        {
            using var iap = new IapService();
            var store = new ThrowingStoreAdapter();

            Assert.Throws<InvalidOperationException>(() => iap.SetStoreAdapter(store));
            Assert.That(iap.IsStoreStarting, Is.False);
            Assert.Throws<InvalidOperationException>(() => iap.SetStoreAdapter(store));
            Assert.That(store.Initializes, Is.EqualTo(2), "a retry starts the store again");
        }

        private sealed class ThrowingStoreAdapter : IIapStoreAdapter
        {
            public int Initializes;
            public void Initialize(List<ProductDefinition> products, Action<bool> onInitialized) { Initializes++; throw new InvalidOperationException("no billing"); }
            public void Purchase(string productId, Action<bool, string> onComplete) => onComplete?.Invoke(false, "unavailable");
            public void Restore(Action<bool> onComplete) => onComplete?.Invoke(false);
            public bool IsOwned(string productId) => false;
        }

        [Test]
        public void ALateAnswerOfAReplacedStore_DoesNotEndTheNewStart()
        {
            using var iap = new IapService();
            int raised = 0;
            iap.StoreChanged += () => raised++;
            var first = new DeferredStoreAdapter();
            var second = new DeferredStoreAdapter();

            iap.SetStoreAdapter(first);
            iap.SetStoreAdapter(second);
            first.Answer(true);

            Assert.That(iap.IsStoreStarting, Is.True);
            Assert.That(raised, Is.EqualTo(0));
        }
    }
}
