# Store policy research, 2026-12-09

The Google Play and App Store rules that bear on the Nexus packages (ads, purchases, analytics and crash reports, local
notifications, in-app review and update, share sheet), read live on 2026-12-09 from the sources named in each row. Each rule is
paraphrased. A rule marked "not read" was not found on an official page that day and is not relied on. This is a dated
snapshot: it is not updated, and the next reading goes in a new file.

## Google Play

| Area | Rule | Source |
|---|---|---|
| Target API | New apps and app updates must target Android 16 (API 36) or higher from 2026-08-31. Existing apps must target API 35 or higher to stay available to new users on newer Android versions. The extension window closed on 2026-11-01. | https://support.google.com/googleplay/android-developer/answer/11926878, https://developer.android.com/google/play/requirements/target-sdk |
| 16 KB pages | Apps targeting API 35 or higher must support 16 KB page sizes on 64-bit devices. From 2027-02-01, an update without that support cannot be released. Native code inside SDKs counts. | https://developer.android.com/guide/practices/page-sizes |
| Android 16 back | For apps targeting API 36, Android 16 no longer calls `onBackPressed` and does not dispatch `KEYCODE_BACK`. Predictive back is on unless the app opts out. | https://developer.android.com/about/versions/16/behavior-changes-16 |
| Edge-to-edge | Edge-to-edge is enforced for API 35 on Android 15. The opt-out is ignored for API 36 on Android 16. | https://developer.android.com/about/versions/15/behavior-changes-15, https://developer.android.com/about/versions/16/behavior-changes-16 |
| Interstitials | No full-screen interstitial that appears unexpectedly, at the start of a level or content segment, or before the splash or loading screen. An interstitial must be closable after 15 s, unless it is opt-in or follows a non-interrupting action such as a score screen. | https://support.google.com/googleplay/android-developer/answer/9857753 |
| Rewarded | Rewarded ads the user explicitly opts into are exempt from the Better Ads restrictions. A rule that the reward must be granted was not read. | https://support.google.com/googleplay/android-developer/answer/9857753 |
| Disruptive ads | The app must not force an ad click or ad-related personal data before use. Blocking ads must be dismissable without penalty, with no fake close buttons. | https://support.google.com/googleplay/android-developer/answer/9857753 |
| Families | Ads shown to children, or to users of unknown age, must come only from Families Self-Certified Ads SDKs, with no interest-based or remarketing ads. Ad walls, launch interstitials and ads not closable after 5 s are not allowed. A child-only app sends no persistent identifier (AAID). A mixed-audience app needs a neutral age screen. | https://support.google.com/googleplay/android-developer/answer/9893335 |
| Mediation | A mediation platform used for child audiences uses only self-certified SDKs and passes the content rating and the child-directed flag. | https://support.google.com/googleplay/android-developer/answer/9900633 |
| Data safety | Data that any SDK sends off the device is declared in the Data safety form. Data kept on the device is not. The advertising ID is declared under "Device or other IDs". | https://support.google.com/googleplay/android-developer/answer/10787469 |
| Prominent disclosure | Collection outside user expectations needs an in-app disclosure and an affirmative action before the consent or permission request. | https://support.google.com/googleplay/android-developer/answer/10144311 |
| Advertising ID | Apps targeting Android 13 or higher that read the ID declare `com.google.android.gms.permission.AD_ID`. A deleted ID reads as zeros. | https://support.google.com/googleplay/android-developer/answer/6048248 |
| EU consent | Personalized ads in the EEA and the UK need a Google-certified CMP integrated with the IAB TCF, and Switzerland since 2024-07-31. Other traffic gets non-personalized or limited ads. | https://support.google.com/admob/answer/13554116 |
| Payments | Digital goods, virtual currency, extra lives and ad-free versions use Google Play Billing. Virtual currency stays in its app. Loot-box odds are disclosed before purchase. No steering to other payment methods outside the listed programs. A restore rule was not read. | https://support.google.com/googleplay/android-developer/answer/9858738 |
| Subscriptions | Price, billing period and renewal are disclosed before purchase, and cancellation is easy. | https://support.google.com/googleplay/android-developer/answer/9900533 |
| Notifications | Android 13 and higher need the runtime `POST_NOTIFICATIONS` grant. Notifications are off on a fresh install until granted. | https://developer.android.com/develop/ui/views/notifications/notification-permission |
| Exact alarms | For apps targeting 33 or higher, `SCHEDULE_EXACT_ALARM` is denied by default on new installs. `USE_EXACT_ALARM` is for calendar and alarm apps only. | https://developer.android.com/about/versions/14/changes/schedule-exact-alarms |
| In-app review | No question before or during the review card, and the card is shown unmodified. The quota is undisclosed, so no button triggers it. | https://developer.android.com/guide/playcore/in-app-review |
| In-app update | Flexible and immediate flows; not compatible with OBB expansion files. | https://developer.android.com/guide/playcore/in-app-updates |
| Account deletion | An app that lets users create an account offers deletion in the app and on the web. | https://support.google.com/googleplay/android-developer/answer/13327111 |
| Policy update 2026-10-29 | New restricted permissions: Local Network and Manage Contacts. The Families Self-Certified Ads SDK program is open again. The Play Age Signals API is global. | https://support.google.com/googleplay/android-developer/answer/18100766 |

## App Store

| Area | Rule | Source |
|---|---|---|
| Xcode and SDK | Uploads are built with Xcode 26 and the iOS 26 SDK since 2026-04-28. They target iOS 13 or later since 2026-09-09. | https://developer.apple.com/news/upcoming-requirements/ |
| Required-reason APIs | Since 2024-05-01, App Store Connect rejects an app that uses a required-reason API without an approved reason in its privacy manifest. Code in the app reports in the app's manifest, and code in an SDK in the SDK's own. | https://developer.apple.com/tutorials/data/documentation/bundleresources/describing-use-of-required-reason-api.json |
| Reason codes | UserDefaults: CA92.1, 1C8F.1, C56D.1, AC6B.1. FileTimestamp: DDA9.1, C617.1, 3B52.1, 0A2A.1. SystemBootTime (`systemUptime`, `mach_absolute_time`): 35F9.1 (time between in-app events), 8FFB.1, 3D61.1. DiskSpace: 85F4.1, E174.1, 7D9E.1, B728.1. ActiveKeyboards: 3EC4.1, 54BD.1. | https://developer.apple.com/tutorials/data/documentation/bundleresources/app-privacy-configuration/nsprivacyaccessedapitypes/nsprivacyaccessedapitype.json |
| Collected data types | 35 `NSPrivacyCollectedDataType*` constants and 6 purposes: Analytics, AppFunctionality, DeveloperAdvertising, Other, ProductPersonalization, ThirdPartyAdvertising. | https://developer.apple.com/tutorials/data/documentation/bundleresources/app-privacy-configuration/nsprivacycollecteddatatypes/nsprivacycollecteddatatype.json, `.../nsprivacycollecteddatatypepurposes.json` |
| Tracking | `NSPrivacyTrackingDomains` is required when `NSPrivacyTracking` is true. Requests to those domains fail without ATT permission. | https://developer.apple.com/tutorials/data/documentation/bundleresources/privacy-manifest-files.json |
| Third-party SDKs | SDKs on Apple's list ship a signed privacy manifest; the list includes UnityFramework and the Firebase modules. | https://developer.apple.com/support/third-party-SDK-requirements/ |
| ATT | Tracking or reading the IDFA needs ATT permission; without it the IDFA is zeros. `NSUserTrackingUsageDescription` is required, or the app crashes. No feature is gated on consent and no incentive is offered (5.1.2(i)). | https://developer.apple.com/app-store/user-privacy-and-data-use/, https://developer.apple.com/tutorials/data/documentation/bundleresources/information-property-list/nsusertrackingusagedescription.json |
| IAP (3.1.1) | Features and digital content use IAP. Non-expiring purchases need a restore mechanism. Loot-box odds are disclosed. | https://developer.apple.com/app-store/review/guidelines/ |
| Hidden features (2.5.19) | Hidden, dormant or undocumented features moved from 2.3.1 to 2.5.19 on 2026-10-16. Metadata matches the app (2.3), and the submission is complete with working IAP (2.1). | https://developer.apple.com/news/?id=92th7e5i, https://developer.apple.com/app-store/review/guidelines/ |
| Review prompt (5.6.1) | Use Apple's API; custom review prompts are not allowed. The system shows the prompt at most three times in 365 days. `SKStoreReviewController.requestReview` is deprecated from iOS 18 for `AppStore.requestReview(in:)`, and is not to be called from a button. | https://developer.apple.com/app-store/review/guidelines/, https://developer.apple.com/tutorials/data/documentation/storekit/skstorereviewcontroller/requestreview(in:).json |
| Incentives (3.2.2) | No forced ratings or reviews. Rewarding an in-app action such as watching an ad is allowed. | https://developer.apple.com/app-store/review/guidelines/ |
| Kids (1.3) | No outside links or purchase prompts without a parental gate; third-party analytics and ads are restricted. | https://developer.apple.com/app-store/review/guidelines/ |
| Notifications | Ask in context, not at first launch by default. Push is never required to function, and promotional push needs opt-in and an in-app opt-out (4.5.4). | https://developer.apple.com/tutorials/data/documentation/usernotifications/asking-permission-to-use-notifications.json, https://developer.apple.com/app-store/review/guidelines/ |
| Export compliance | `ITSAppUsesNonExemptEncryption` NO means no encryption, or only exempt encryption. Without the key, App Store Connect asks at every upload. | https://developer.apple.com/tutorials/data/documentation/bundleresources/information-property-list/itsappusesnonexemptencryption.json |
| Age rating | New content descriptors took effect on 2026-11-16. Declarations for shared location and dating are due 2027-01-12. | https://developer.apple.com/news/upcoming-requirements/ |
| Account deletion (5.1.1(v)) | An app that creates accounts offers deletion inside the app. | https://developer.apple.com/news/upcoming-requirements/ |

Not read on either store: the Google Play rules on restoring purchases and on granting rewarded-ad rewards, the incentive rule for Play in-app review, specific US state privacy laws, and Apple's local-notification-specific guideline text.
