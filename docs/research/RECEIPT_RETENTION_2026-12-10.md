# Receipt retention in `EconomyService` (issue #450)

Design note, 2026-12-10. It is input for the owner's decision and changes no code. Its question is how long an `EarnOnce` receipt id must be
kept so that a reward cannot be paid twice, and what keeping it costs.

## The contract today

`EarnOnce(currency, amount, receiptId, reason)` pays a receipt once. The balance and the set of applied receipt ids are
written in one wallet value, so they commit together (#350). The set only grows, and the core README promises the ids
are kept for the save's lifetime. Every write of that currency encodes the whole set.

## Who writes receipt ids

The package runtime never calls `EarnOnce`; games do. As of 2026-12-10:

| Caller | Currency | Receipt id | Where it can come back from |
|---|---|---|---|
| ChipCrisis `RewardDelivery.cs:232` | `Money`, the main currency | the ads family's reward receipt | the pending reward row, until the game acknowledges it |
| Formatron `TripleReward.cs:366`, `:428` | `Armory.Coin`, the main currency | the ads family's reward receipt | the same |
| a game's one-time grant (the README's tutorial example) | any | the game's own constant | the game calls it again whenever its code runs |

The ads family makes the reward id itself: `AdController.cs:445` builds `UtcDay-sequence-guid8` (for example
`739959-1-36ece68d` in the 2026-12-10 persistence probe). The id is kept in `RewardReceipts` (`Events.cs`) until
`Acknowledge` removes it. The bridge acknowledges after the game pays (`NexusAdsAdapter.cs:74`, `:83`). After that,
the only way the same id comes back is a restored copy of the pending row: a device backup or a cloud restore of an
older save.

No game pays an in-app purchase with `EarnOnce` today. If one does, the store facts below set its window.

## Store and SDK redelivery

Read on official pages on 2026-12-10. "Not stated" means the page is silent.

| Source | How long the same delivery can come back | Id |
|---|---|---|
| Google Play Billing | An unacknowledged purchase is refunded automatically after three days. The window starts when the purchase leaves `PENDING` ([integrate](https://developer.android.com/google/play/billing/integrate)). `queryPurchasesAsync` returns only non-consumed one-time purchases. The pending duration and the voided-purchase retention are not stated. | `purchaseToken` is globally unique. Do not use `orderId` for duplicates ([security](https://developer.android.com/google/play/billing/security)). |
| Apple StoreKit 2 | `Transaction.updates` delivers unfinished transactions once at app launch ([updates](https://developer.apple.com/documentation/storekit/transaction/updates)); how often across launches is not stated. Finished consumables are not in `currentEntitlements`. The Ask to Buy duration is not stated. | Each transaction has a unique id ([Transaction.id](https://developer.apple.com/documentation/storekit/transaction/id)). |
| Unity IAP 5 | A pending order is invoked again at every initialization and fetch until it is confirmed ([purchases](https://docs.unity.com/en-us/iap/purchases)). | `transactionId`, unique for the purchase. |
| LevelPlay server-to-server rewards | 20 retries in the 24 hours after the original callback, then one a day for 7 days ([S2S callback](https://docs.unity.com/en-us/grow/levelplay/platform/settings/server-to-server-callback)). | `EVENT_ID`, unique per completed event. Nexus does not use S2S; its rewards are client-side. |
| AdMob rewarded SSV | Up to five retries, one second apart ([SSV](https://developers.google.com/admob/android/ssv)). | `transaction_id`, unique per reward grant. Nexus does not use SSV. |

In every source, the window ends when the game confirms or acknowledges the delivery; Play refunds an unacknowledged purchase after three days, and LevelPlay's S2S retries stop after 8 days. Apple and Unity IAP state no upper bound. The
exception is the restore of an old copy, which has no window at all.

## What it costs

These figures were measured on 2026-11-24 on `e2164d79` (host: Ryzen 9 5900X, .NET 10.0.15, real `EncryptedStorageService`,
median of 25; the table is on #450):

| receipts | wallet chars | Earn + flush, ms | Earn alloc, KB |
|---|---|---|---|
| 0 | 0 | 6.19 | 2 |
| 1,000 | 49,352 | 6.99 | 310 |
| 5,000 | 246,688 | 7.94 | 1,417 |
| 20,000 | 986,688 | 11.44 | 5,663 |

That table predates two changes:
- Since `837bc9e1` (2026-12-09), the encoded receipt part is cached per currency (option D below). A write of the
  currency encodes only the balance header and joins it to the cached part. The harness measures 3,392 B at 100
  receipts and 66,864 B at 2,000 (`EconomyReceiptTests`). The remaining 33 B per receipt is the wallet string itself,
  which the store API takes as one string.
- Since `d8a0a90c` (2026-12-10), a flush of another currency skips an unchanged receipt wallet: 264 B at both counts.

What remains is the currency's own writes. In both games that currency is the main one, so every ordinary earn or spend
of `Money` or `Coin` builds the whole wallet string (33 B per receipt), and `EncryptedStorageService` encrypts it whole
at the next save. At 10 rewarded ads a day, a player holds about 3,650 receipts after a year.

Measured again on 2026-12-10 on `82690b02`, with the same setup as the table above (host: .NET 10.0.16, 24 cores, real
`EncryptedStorageService`, no save throttler so each write saves, median of 25): `dotnet run --project
tools/nexus-benchmark -c Release -- --receipt-cost`. Output: `Nexus/artifacts/cycle-20261210/receipt-cost-host.txt`,
printed in the machine's Turkish number format before the probe was made culture-invariant.

| receipts | wallet chars | Earn + save, ms | Earn alloc, KB | EarnOnce + save, ms | EarnOnce alloc, KB |
|---|---|---|---|---|---|
| 0 | 316 | 4.93 | 1 | 10.44 | 3 |
| 1,000 | 49,652 | 7.49 | 146 | 7.89 | 540 |
| 3,650 | 180,384 | 7.79 | 529 | 8.49 | 2,015 |
| 5,000 | 246,984 | 7.58 | 724 | 9.53 | 2,563 |
| 20,000 | 986,984 | 9.59 | 2,892 | 11.66 | 10,241 |

An ordinary earn now allocates about half of what it did on 2026-11-24 (146 KB against 310 KB at 1,000 receipts), and
its time is about the fixed save cost. An `EarnOnce` still allocates about 0.55 KB per receipt, because a new id
changes the set and the cached part is built again; it runs once per rewarded ad. The 0-receipt `EarnOnce` time on
the host (10.44 ms) is an outlier of that run: the warm-up call had already written the wallet key, and the phone shows
no such gap (0.52 ms).

The same probe on the phone (POCO X6 Pro 2311DRK48G, Android 16, IL2CPP development build with High stripping on
Unity 6000.6.12f1, `NexusVerify.NexusVerifyBuild.BuildAndroidIL2CPPDevelopmentStripped`, then
`adb shell am start -W -n com.UnityTechnologies.com.unity.template.urpblank/com.unity3d.player.UnityPlayerGameActivity
--es nexusProbe receiptcost` and `adb logcat -d -s Unity`; `Assets/Scripts/Verify/ReceiptCostProbe.cs`; output in
`Nexus/artifacts/receipt-cost-20261210/receipt-cost-phone.txt`, APK SHA-256 `fedad08b…3b3d`). The allocation columns
read 0 there, because the thread's allocation counter does not move on IL2CPP, so only the time is a phone result:

| receipts | wallet chars | Earn + save, ms | EarnOnce + save, ms |
|---|---|---|---|
| 0 | 316 | 0.51 | 0.52 |
| 1,000 | 49,652 | 1.84 | 2.51 |
| 3,650 | 180,384 | 5.26 | 9.26 |
| 5,000 | 246,984 | 7.00 | 12.27 |
| 20,000 | 986,984 | 30.91 | 43.51 |

The time grows with the set, about 1.5 ms per 1,000 receipts. It is paid when the currency's wallet is saved; a game whose
economy saves through a save throttler pays it per save, not per earn.

## Options

| Option | What could be paid twice | Other cost |
|---|---|---|
| A. Count cap: drop the oldest id beyond N | A one-time grant whose id was dropped. An ad reward paid but not yet acknowledged when its id is dropped. Any id in a restored old save. | Breaks the README's lifetime promise; games must be told. |
| B. Age window: drop ids older than D days | Ad ids carry their UTC day, so their age is known. Other ids carry no date and would need a stored time. A one-time grant older than D. A restored save older than D. A device clock set forward drops early. | The same promise change; a stored time per id for non-ad ids. |
| C. Window per source: ids tagged by source, with a window per tag and untagged ids kept forever | Only a restored old save, within each tag's window. | A new `EarnOnce` overload or id prefix, and a wallet format version. |
| D. Encoded-segment cache: keep the encoded receipt part and encode only the header | Nothing; no id is dropped. | Done in `837bc9e1`: it removed the re-encoding (79 B to 33 B per receipt). The wallet string, the disk write and the encryption still grow with the set. |
| E. Receipts in their own key | Balance and receipts no longer commit together (#350). A crash between the two writes pays twice or loses the payment. | Rejected by #350's contract. |

Only D keeps today's guarantee. A, B and C each trade a small double-payment risk, mostly in the restore case, for a
bounded set.

## Decision

D is done (`837bc9e1`), and with it everything that is money-safe. A smaller wallet needs a bound on the set (A, B or
C), and each of those can pay twice. The owner asked on 2026-12-10 to measure on the phone and close #450 (their
earlier "build D" was answered before this note learned D had shipped). On the phone, a year of receipts at 10 rewarded
ads a day (3,650) costs 5.3 ms per save of that currency, a third of a 60 fps frame. 20,000 receipts, about five and a
half years at that rate, cost 31 ms, a visible hitch on the frame that saves. #450 closes with the set unbounded. A game
that expects more receipts than that should open a new issue for C, the window per source.
