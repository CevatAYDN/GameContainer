using System;
using Nexus.Editor.Tests;

namespace NexusBench
{
    public static class EconomyUnreadableSuite
    {
        public static int Run()
        {
            var tests = new EconomyUnreadableBalanceTests();
            int failures = 0;
            Check(nameof(tests.LongReadFault_ThenDispose_PreservesTheOriginal1000AndBytes), tests.LongReadFault_ThenDispose_PreservesTheOriginal1000AndBytes);
            Check(nameof(tests.CanonicalBigReadFault_PreservesCanonicalAndReadableLegacy), tests.CanonicalBigReadFault_PreservesCanonicalAndReadableLegacy);
            Check(nameof(tests.CorruptLongRead_ThenDispose_PreservesEvidenceInsteadOfWritingZero), tests.CorruptLongRead_ThenDispose_PreservesEvidenceInsteadOfWritingZero);
            Check(nameof(tests.UnavailableBalances_RejectEveryReadAndMutation_WithoutChangingCanonicalOrLegacy), tests.UnavailableBalances_RejectEveryReadAndMutation_WithoutChangingCanonicalOrLegacy);
            Check(nameof(tests.TransientRecovery_RetriesSameEconomyInstance_AndResumesNormalMutation), tests.TransientRecovery_RetriesSameEconomyInstance_AndResumesNormalMutation);
            Check(nameof(tests.CorruptImportRecovery_RetriesSameEconomyInstance_AndResumesNormalMutation), tests.CorruptImportRecovery_RetriesSameEconomyInstance_AndResumesNormalMutation);
            Check(nameof(tests.HealthyCurrencyAndSharedThrottlerFlush_DoNotPersistFailedLoads), tests.HealthyCurrencyAndSharedThrottlerFlush_DoNotPersistFailedLoads);
            Check(nameof(tests.MalformedCanonicalNumbers_ThrowAndPreserveStoredValues), tests.MalformedCanonicalNumbers_ThrowAndPreserveStoredValues);
            Check(nameof(tests.AbsentAndHealthyBalances_RetainNormalPersistenceAndPromotion), tests.AbsentAndHealthyBalances_RetainNormalPersistenceAndPromotion);
            Check(nameof(tests.NativeTypedStores_DoNotRequireFrameworkStringEncoding), tests.NativeTypedStores_DoNotRequireFrameworkStringEncoding);
            Check(nameof(tests.LegacyLocaleAndSentinelValues_RetainExistingNumericDecoding), tests.LegacyLocaleAndSentinelValues_RetainExistingNumericDecoding);
            Check(nameof(tests.InvalidAmountsAndDisposedRefusals_RemainIndependentOfUnreadableStorage), tests.InvalidAmountsAndDisposedRefusals_RemainIndependentOfUnreadableStorage);
            Check(nameof(tests.LoadedBigBalance_RemainsAuthoritativeForItsLongViewDuringAReadFault), tests.LoadedBigBalance_RemainsAuthoritativeForItsLongViewDuringAReadFault);
            Check(nameof(tests.EconomyStoreOverride_UnreadableBalancePreservesBothStores_AndRetriesAfterImport), tests.EconomyStoreOverride_UnreadableBalancePreservesBothStores_AndRetriesAfterImport);
            Check(nameof(tests.SlowFirstTouch_DoesNotHoldTheBalanceLock), tests.SlowFirstTouch_DoesNotHoldTheBalanceLock);
            Check(nameof(tests.RecoveredConcurrentMutations_AndReentrantSubscribers_PreserveBalances), tests.RecoveredConcurrentMutations_AndReentrantSubscribers_PreserveBalances);
            Check(nameof(tests.Import_OfALoadedCurrency_ReplacesItsBalanceAndReceipts), tests.Import_OfALoadedCurrency_ReplacesItsBalanceAndReceipts);
            Check(nameof(tests.Import_WithAPendingThrottledPersist_TheFlushKeepsTheImport), tests.Import_WithAPendingThrottledPersist_TheFlushKeepsTheImport);
            Check(nameof(tests.Import_WhileAnotherThreadEarns_DoesNotDeadlock), tests.Import_WhileAnotherThreadEarns_DoesNotDeadlock);
            Check(nameof(tests.ACustomStoreWithoutTheEvent_StillWorks), tests.ACustomStoreWithoutTheEvent_StillWorks);
            Check(nameof(tests.Import_OfAnUndecodableWallet_BehavesAsAFreshServiceOnTheSameStore), tests.Import_OfAnUndecodableWallet_BehavesAsAFreshServiceOnTheSameStore);
            Check(nameof(tests.Import_OfAPrefetchedButNotLoadedCurrency_IsReadAtTheFirstTouch), tests.Import_OfAPrefetchedButNotLoadedCurrency_IsReadAtTheFirstTouch);
            Check(nameof(tests.Import_ThroughEachKeyForm_ReplacesTheLoadedBalance), tests.Import_ThroughEachKeyForm_ReplacesTheLoadedBalance);
            Check(nameof(tests.Import_FlushBeforeTheNotification_DoesNotWriteTheOldBalanceOverTheImport), tests.Import_FlushBeforeTheNotification_DoesNotWriteTheOldBalanceOverTheImport);
            Check(nameof(tests.Import_AfterAnUndecodableImport_StillReachesAnEarlierSubscriber), tests.Import_AfterAnUndecodableImport_StillReachesAnEarlierSubscriber);
            Check(nameof(tests.Import_EarnOnceBeforeTheNotification_LandsOnTheImportedBalance), tests.Import_EarnOnceBeforeTheNotification_LandsOnTheImportedBalance);
            Check(nameof(tests.Import_FlushThatAlreadyReadTheOldBalance_DoesNotWriteItOverTheImport), tests.Import_FlushThatAlreadyReadTheOldBalance_DoesNotWriteItOverTheImport);
            Check(nameof(tests.Import_FlushBeforeTheNotification_ThroughAForwardingDecorator_DoesNotWriteTheOldBalanceOverTheImport), tests.Import_FlushBeforeTheNotification_ThroughAForwardingDecorator_DoesNotWriteTheOldBalanceOverTheImport);
            Check(nameof(tests.Import_SpendBeforeTheNotification_IsJudgedAgainstTheImportedBalance), tests.Import_SpendBeforeTheNotification_IsJudgedAgainstTheImportedBalance);
            Check(nameof(tests.Import_EarnBeforeTheNotification_LandsOnTheImportedBalance), tests.Import_EarnBeforeTheNotification_LandsOnTheImportedBalance);
            Check(nameof(tests.Import_ThrottledEarnBeforeTheNotification_IsNotDiscardedByTheNotification), tests.Import_ThrottledEarnBeforeTheNotification_IsNotDiscardedByTheNotification);
            Check(nameof(tests.Import_WhoseNotificationStartedBeforeTheEconomysFirstSubscription_DoesNotSwallowTheNextImport), tests.Import_WhoseNotificationStartedBeforeTheEconomysFirstSubscription_DoesNotSwallowTheNextImport);
            Check(nameof(tests.Import_DrainedByALaterSubscriberAfterTheEconomyApplied_DoesNotSwallowTheNextImport), tests.Import_DrainedByALaterSubscriberAfterTheEconomyApplied_DoesNotSwallowTheNextImport);
            Check(nameof(tests.Import_TwoImportsOfOneKeyBeforeTheFirstNotification_DoNotDiscardAThrottledEarn), tests.Import_TwoImportsOfOneKeyBeforeTheFirstNotification_DoNotDiscardAThrottledEarn);
            Check(nameof(tests.Import_SetBalanceBeforeTheNotification_KeepsTheImportedReceipts), tests.Import_SetBalanceBeforeTheNotification_KeepsTheImportedReceipts);
            Check(nameof(tests.Import_EarnBigOnceBeforeTheNotification_LandsOnTheImportedBalance), tests.Import_EarnBigOnceBeforeTheNotification_LandsOnTheImportedBalance);
            return failures;

            void Check(string name, Action test)
            {
                bool ok = true;
                string detail = "public economy and durable-file assertions passed";
                try { test(); }
                catch (Exception ex) { ok = false; detail = ex.GetType().Name + ": " + ex.Message; failures++; }
                Console.WriteLine($"[EconomyUnreadable] {(ok ? "PASS" : "FAIL")} {name}: {detail}");
                ResultSink.Capture("EconomyUnreadable", name, ok, detail);
            }
        }
    }
}
