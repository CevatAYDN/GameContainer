> **Kimin için:** `com.nexus.ads` ile oyun yayınlayan herkes. Bir sağlayıcıyı etkinleştirmeden önce okuyun.

# Politika uyum kaydı

Paketin bağlanabildiği her platformun yayıncının uyması gereken politikaları var. Bu kayıt platform
başına resmi politika sayfasını, okunduğu günü, ödüllü ve geçiş reklamı olan bir mobil oyuna uygulanan
kuralları ve her kuralın pakette nerede karşılandığını listeler. Platformun güncel resmi metni her zaman
bu dosyanın önündedir; buradaki bir kural ile sayfa çelişirse bu depoda issue açın.

Aşağıdaki her sayfanın okunma tarihi: **2026-10-24**. İngilizce aslı:
[POLICY_COMPLIANCE.md](POLICY_COMPLIANCE.md).

## Bir kural nasıl karşılanır

| İşaret | Anlamı |
|---|---|
| **Kod** | `PolicyGuard` (`Nexus.Ads.Core` içinde) çağrıyı çalışma anında engeller. Engel kapatılamaz; yer ve uzaktan gelen değerler korumanın alt sınırlarına kırpılır. Her engel bir `PolicyViolation` olayı yayar. |
| **Doğrulayıcı** | `AdsValidator` (editör, `RunCli`, pre-build kancası) projenin ayarlarından ve bir proje sondasından kontrol başına `pass`, `warn` ya da `fail` raporlar; parantezdeki kontrol kimlikleri paket README'sindekilerdir. |
| **Geliştirici** | Kodla zorlanamaz; Reklamlar bölümünün Kurulum sekmesindeki kontrol listesinde ve burada yer alır. |
| **SDK** | Reklamı mediation ya da ağ SDK'sı çizer ve davranışına (kapatma düğmesi, sayaçlar) sahiptir; paket reklam görünümüne hiç dokunmaz. |

**Paket** sütunundaki kural adları, Aşama 2 kodunun ve testlerinin kullandığı `PolicyGuard` kural
kimlikleridir (issue #10).

## Google AdMob

Okunan sayfalar: [AdMob ve AdSense program politikaları](https://support.google.com/admob/answer/6128543),
[Davranış politikaları](https://support.google.com/admob/answer/2753860),
[Geçersiz trafik](https://support.google.com/admob/answer/3342054),
[İzin verilmeyen geçiş reklamı uygulamaları](https://support.google.com/admob/answer/6201362),
[Önerilen geçiş reklamı uygulamaları](https://support.google.com/admob/answer/6201350),
[Ödül sunan reklam politikaları](https://support.google.com/admob/answer/7313578),
[AdMob ile Google Play Aileler politikasına uyum](https://support.google.com/admob/answer/6223431),
[Reklam kimliği izni](https://support.google.com/admob/answer/11402075),
[Test reklamları (Unity)](https://developers.google.com/admob/unity/test-ads).

| Kural (resmi ifade, kısaltılmış) | Paket |
|---|---|
| "Publishers may not click their own ads"; "Testing your own ads by clicking on them is not allowed." (Yayıncı kendi reklamına tıklayamaz; tıklayarak test yasak.) | **Geliştirici**: canlı reklama asla dokunma. **Kod** `TestModeRequired`: development build yalnızca Google'ın örnek birimlerini yükler; **Doğrulayıcı** Google'ın örnek kimliklerinden farklı bir Test sekmesini (`keys.test.official`) ve onları taşıyan bir Release sekmesini (`keys.release.testdata`) durdurur. |
| "If a publisher opens additional accounts, the accounts will be flagged as duplicates." (Ek hesap açılırsa kopya sayılır.) | **Geliştirici**: tek AdMob hesabı. |
| Geçersiz trafik: yayıncının kendi canlı reklamına tıklaması, tıklamaya teşvik; "it is your responsibility as the publisher to ensure that the traffic on your ads is valid" (trafiğin geçerliliği yayıncının sorumluluğudur). | **Geliştirici**: kimseden tıklama isteme; canlı birimli build'i test edenlere verme. **Kod** `UnregisteredDevice` (LevelPlay/MAX satırlarına bakın: development build listede olmayan cihazda canlı reklam istemez). |
| "Do not place interstitial ads on app load and when exiting apps" (açılışta ve çıkışta geçiş reklamı yok); geçiş reklamı yalnızca içerik sayfaları arasında; arka planda reklam çalışamaz. | **Kod** `InterstitialNaturalBreakOnly` (`NaturalBreak` işaretsiz yerde geçiş reklamı gösterilemez), `NoAdInBackground`. |
| "You should place no more than one interstitial ad after every two user actions" (her iki kullanıcı eyleminde en fazla bir geçiş reklamı); bir öncekinin kapanmasının hemen ardından yok; her tıklamada yok. | **Kod** `InterstitialFrequency` (geçiş reklamları arası en az süre, ilk gösterim gecikmesi, oturum ve gün başına üst sınır; oyun kendi geçiş reklamını eklemez). |
| Reklam, kullanıcı bir işe dalmışken (oyun oynarken) aniden çıkamaz. Önerilen: "Sonraki seviye" düğmesinden önce, önceden yüklenmiş. | **Kod** `InterstitialNaturalBreakOnly`; başlatma sonrası ve her gösterimden sonra önceden yükleme denetleyicinin varsayılanıdır. |
| Ödüllü reklam "must only be served after a user affirmatively and unambiguously opts in" (yalnızca açık kullanıcı onayıyla); gereken eylem ve ödül açıkça gösterilir; ödül tamamlanınca verilmek zorundadır. | **Kod** `RewardedOnRequestOnly` (kullanıcı isteği olmadan ödüllü gösterim yok; gösterim başına bir makbuz: SDK ödülü kazanıldı diye bildirince, daha önce bildirmediyse gösterimin cevabında yazılır ve `Rewarded` sonucuyla oyuna verilir; kapanıştan önce süreç ölürse makbuz durur, #497; `Closed` ya da `Failed` arkasındaki ya da `Closed`'dan sonra gelen kazanılmış ödül bekleyen ödül olarak kalır ve `AdFailureLog` onu her derlemede `AdController.RewardRetainedDetail` olarak yazar, #498; harness AC79-AC82). **Geliştirici**: düğme ödülü ve miktarı yazar. |
| Yenileme aralığı SDK'nın izin verdiği aralığın dışına çıkamaz. | **Kod** `NoAutomaticRequests` (istekler yalnızca önceden yükleme ve yeniden deneme politikasından gelir; yenileme döngüsü yok). |
| Aileler: çocukları içeren uygulamalar "must use a Google Play Families self-certified ads SDK or mediation platform"; mediation isteklerinde yaş işlemi CHILD ve içerik derecesi G. | **Kod** `ChildSettingsForwarded` (`AdsSettings`'teki tek çocuk bayrağı ve içerik derecesi her sağlayıcıya iletilir). **Doğrulayıcı** çocuklara yönelik uygulamada Google'ın öz-sertifikalı listesinde olmayan ya da çocuk uygulamasını yasaklayan bir ağın adapter'ı varsa uyarır (`child.networks`, adapter paket ve klasör adlarından algılanır; aşağıdaki tablo). |
| Onay ([Privacy and messaging](https://developers.google.com/admob/unity/privacy) ve [Targeting](https://developers.google.com/admob/unity/targeting), 2026-10-24'te okundu): kullanıcının onay bilgisi "at every app launch" (her açılışta) `Update()` ile güncellenir; `CanRequestAds()` `Update()` çağrısından hemen sonra kontrol edilebilir, çünkü UMP onayı önceki oturumda almış olabilir; yaş işlemi: `AgeRestrictedTreatment`, kullanımdan kalkan `TagForChildDirectedTreatment` ve `TagForUnderAgeOfConsent`'in yerini alır ve `Child` ikisini de karşılar. | **Kod** `NoRequestBeforeConsent`, `ChildSettingsForwarded`: `AdMobProvider` SDK başlamadan önce UMP güncellemesini ve formunu her açılışta çalıştırır (önceki oturumdan kalan onay izin veriyorsa reklamlar hemen yüklenir) ve çocuklara yönelik ya da onay yaşı altı bayrağında `AgeRestrictedTreatment.Child` gönderir. |
| AD_ID: GMA SDK 20.4.0+ izni otomatik bildirir; Android 13 hedefleyen uygulamalar için Play bildirimi zorunlu kılar. | **Doğrulayıcı** Android 13+ hedefte özel `AndroidManifest.xml` `com.google.android.gms.permission.AD_ID` taşımıyorsa uyarır (`android.adid`); birleşik manifest yalnızca build'den sonra var olduğundan SDK'ların kendi bildirimleri ona görünmez. |
| Test reklamları: cihaz "RequestConfiguration.TestDeviceIds" ile kaydedilir; yayından önce kaldırılır; test modunda olmadan çok reklama tıklamak hesabın işaretlenmesine yol açar. | **Kod** `TestModeRequired`: development build AdMob'a yalnızca Google'ın örnek birimleriyle ulaşır, bu yüzden her cihaz test reklamı alır; `AdMobProvider.SetTestDevices` Google biçimindeki kimlikleri `RequestConfiguration.TestDeviceIds`'e yalnızca yapılandırma örnek birimlerle çalışırken geçirir; **Doğrulayıcı** örnek birimli Release sekmesini durdurur (`keys.release.testdata`); test cihazları yalnızca Test sekmesinde yaşar ve `ProviderGate` cihaz taşıyan bir release yapılandırmasını reddeder (`TestModeRequired`). |

AdMob için yayımlanmış tek test verisi Google'ın örnek kimlikleridir; geldikleri sayfayla birlikte
`Editor/PlatformCatalog.json` içinde durur. Uygulama kimlikleri: Android
`ca-app-pub-3940256099942544~3347511713`, iOS `ca-app-pub-3940256099942544~1458002511`
([Android hızlı başlangıç](https://developers.google.com/admob/android/quick-start),
[iOS hızlı başlangıç](https://developers.google.com/admob/ios/quick-start)).

## Google Play

Okunan sayfalar: [Reklam politikası](https://support.google.com/googleplay/android-developer/answer/9857753),
[Aileler politikası](https://support.google.com/googleplay/android-developer/answer/9893335),
[Aileler öz-sertifikalı reklam SDK'ları](https://support.google.com/googleplay/android-developer/answer/9283445),
[Reklam kimliği](https://support.google.com/googleplay/android-developer/answer/6048248),
[Uygulamanızı incelemeye hazırlayın (Uygulama içeriği)](https://support.google.com/googleplay/android-developer/answer/9859455),
[Hedef API düzeyi gereksinimleri](https://developer.android.com/google/play/requirements/target-sdk) (2026-11-01'de okundu).
Aileler kuralı (çocuklara reklam yalnızca Families Self-Certified Ads SDK'larından, açılışta geçiş reklamı yok, yalnız çocuklara yönelik uygulama AAID göndermez) ve Reklam politikasının geçiş reklamı kuralları (açılış ya da yükleme ekranından önce, ya da bir bölümün başında yok; 15 saniye sonra kapatılabilir) 2026-12-09'da yeniden okundu; tarihli notlar [STORE_POLICY_2026-12-09](../../../../docs/research/STORE_POLICY_2026-12-09.md) içinde.

| Kural (resmi ifade, kısaltılmış) | Paket |
|---|---|
| Beklenmedik tam ekran geçiş reklamları yasak; seviye ya da içerik başında reklam yasak; açılış ekranından önce tam ekran reklam yasak. | **Kod** `InterstitialNaturalBreakOnly`, `InterstitialFrequency` (ilk gösterim gecikmesi). |
| 15 saniye sonra kapatılamayan tam ekran geçiş reklamı yasak; "This policy does not apply to rewarded ads which are explicitly opted-in by users." (kullanıcının açıkça seçtiği ödüllü reklamlar hariç). | **SDK** (kapatma düğmesi mediation'ındır); **Kod** `NoAdViewInterference` paketin reklamın üstüne çizmesini ya da boyutunu değiştirmesini engeller. |
| Geçiş reklamını tekrar tekrar gösteren uygulamalar yasak; dokunma ve kaydırmaların ardından art arda geçiş reklamı ihlaldir. | **Kod** `InterstitialFrequency`. |
| Kullanıcı reklama tıklamaya zorlanamaz; reklamlar cezasız kapatılabilmeli; hangi uygulamanın reklam gösterdiği belli olmalı. | **Geliştirici** (arayüz tasarımı); **Kod** `NoAdViewInterference`. |
| "Ad fraud is strictly prohibited." (Reklam sahtekârlığı kesinlikle yasaktır.) | **Geliştirici**; **Kod** `UnregisteredDevice`, `TestModeRequired`. |
| Reklam kimliği yalnızca reklam ve analitik için; Android 13 hedefleyen uygulamalar manifest'te `com.google.android.gms.permission.AD_ID` iznini bildirmek zorunda. | **Doğrulayıcı** (`android.adid`, yalnızca özel manifest: Android 13+ hedefin manifest'i izni taşımıyorsa uyarı, çocuklara yönelik uygulamanınki izni kaldırmıyorsa hata); **Kod**: `AdsBootstrap` kimliği yalnızca kapının onu Test sekmesinin cihaz listesiyle karşılaştırdığı yerde okur (mediation seçili, test modu açık ve örnek birim kullanmayan bir development build). Bu karşılaştırma SDK'nın başlayıp başlamayacağına karar verdiği için okuma onay akışından önce yapılır; release build, editör ve mediation seçmemiş oyun kimliği hiç okumaz (#133). Kimlik hata ayıklama paneli için bellekte kalır, metin olarak yalnızca development build'in `UnregisteredDevice` uyarısında görünür; paket onu ne saklar ne gönderir. **Geliştirici**: Play Console reklam kimliği beyanı. |
| Hedef API (2026-11-01'de okundu): yeni uygulamalar ve güncellemeler 2026-08-31'den itibaren "must target Android 16 (API level 36) or higher to be submitted to Google Play" (Google Play'e gönderilmek için Android 16, API 36 ya da üstünü hedeflemeli), istek üzerine 2026-11-01'e uzatma; mevcut uygulamalar yeni kullanıcılara açık kalmak için API 35 ya da üstünü hedeflemeli. | **Doğrulayıcı** `android.targetapi`: API 36'nın altı Release sekmesinde hata (pre-build kancası release build'i durdurur), Test sekmesinde uyarı; Otomatik, build'in kullandığı API düzeyi olarak okunur (#194). |
| 16 KB sayfa boyutu (2026-12-10'da okundu, [Support 16 KB page sizes](https://developer.android.com/guide/practices/page-sizes)): Android 15 (API 35) ya da üstünü hedefleyen ve güncellemeleri 16 KB sayfa boyutunu desteklemeyen uygulamalar 2027-02-01'den itibaren yayımlanamaz. | **Geliştirici**: oyundaki her yerel kütüphane, SDK'lar dahil. **Kanıt**: [RELEASE_GATES](../../../../docs/RELEASE_GATES.md) içindeki kapı 12 (`tools/device-acceptance`), framework'ün kendi APK'sındaki ARM64 kütüphanelerinin 16 KB hizalamasını denetler (ikili denetim, 16 KB sayfalarda çalışma kanıtı değil). |
| Uygulama içeriği: reklam içerip içermediği, hedef yaş grubu, gizlilik ve güvenlik uygulamaları (Data safety) beyan edilir. | **Geliştirici**: Play Console beyanları; Kurulum sekmesinin kontrol listesi üçünü de adlandırır. |
| Aileler: yalnızca çocuklara yönelik uygulamalar yalnızca öz-sertifikalı SDK sürümlerini kullanır; bu uygulamalar Android reklam kimliğini (AAID) göndermez ve API 33+ hedefte AD_ID iznini istemez (2026-11-01'de okundu); karma kitle "nötr yaş ekranı" ister; çocuklara kişiselleştirilmiş reklam yok; oyunu kesen ödüllü/opt-in reklam 5 saniyede kapatılabilmeli; açılışta geçiş reklamı yok; sayfada birden çok reklam yeri yok. | **Kod** `ChildSettingsForwarded` (LevelPlay: reklam kimliğinden çıkış ve yalnızca Aileler ağları, aşağıda), `InterstitialNaturalBreakOnly`, `NoStackedAds`; **Doğrulayıcı** `child.mediation`, `child.networks`, `android.adid` (çocuklara yönelik uygulama, özel manifest'i reklam SDK'larının birleştirmede eklediği AD_ID'yi kaldırmıyorsa hata alır); **Geliştirici** yaş ekranı ve içerik, karma kitlede kullanıcı başına bayraklar. |

Okunma tarihinde Google'ın Aileler öz-sertifikalı reklam SDK listesi (LevelPlay ve Liftoff eski
adlarıyla geçiyor):

| Ağ | Listede | Google'ın satırı |
|---|---|---|
| Google AdMob | evet | `play-services-ads` 19.0.0 ve üstü |
| Unity LevelPlay (ironSource) | evet | `mediationsdk` 7.2.1 ve üstü |
| Unity Ads | evet | `unity-ads` 4.0.1 ve üstü |
| Liftoff Monetize (Vungle) | evet | `publisher-sdk-android` 6.10.4 ve üstü |
| DT Exchange | evet | `marketplace-sdk` 8.2.1 ve üstü |
| InMobi | evet | `inmobi-ads` 10.5.5 ve üstü |
| Chartboost | evet | `chartboost-sdk` 9.1.1 ve üstü |
| AppLovin MAX | hayır | "AppLovin has left the Families Self-Certified Ads SDK Program." (AppLovin programdan ayrıldı.) |
| Mintegral | hayır | listede yok |
| Pangle | hayır | listede yok |
| Meta Audience Network | hayır | listede yok |

Google'ın 2026-10-29 tarihli politika duyurusu "New applicants can now join this program" (yeni başvurular artık programa katılabilir) diyor
([Families Self-Certified Ads SDK programı](https://support.google.com/googleplay/android-developer/answer/18100766), 2026-12-10'da okundu).
Listeye artık yeni SDK'lar katılabilir, ama MAX, Mintegral, Pangle ve Meta bu kayıt için listede
yeniden kontrol edilmedi; çocukları hedefleyen bir oyun bunları kullanmadan önce Google'ın listesine
bakar; kayıt yeniden kontrol edilene kadar doğrulayıcı bu bileşimde uyarmaya devam eder. Oyunun yapması gereken değişmez: Aileler uygulamasında
yalnızca sertifikalı SDK'lar.

## AppLovin MAX

Okunan sayfalar: [Yayıncı Politikaları](https://legal.applovin.com/policies-publishers/) (sayfa tarihi
2026-09-22), [Yayıncı içerik politikalarına giriş](https://legal.applovin.com/introduction-to-applovins-publisher-content-policies/),
[MAX panel en iyi uygulamalar](https://support.applovin.com/en/max-dashboard/best-practices),
[Unity entegrasyonu](https://support.applovin.com/en/max/unity/overview/integration),
[Test modu (Unity)](https://support.applovin.com/en/max/unity/testing-networks/test-mode).

| Kural (resmi ifade, kısaltılmış) | Paket |
|---|---|
| "Do not mediate MAX in an internal or third-party mediation." "The AppLovin Publisher Policies do not authorize this use of MAX." "It will lead to account suspension." (MAX'i dahili ya da üçüncü taraf mediation içinde çalıştırma; politikalar izin vermez; hesap askısına yol açar.) Politikalar: AppLovin'e "only through a single mediation integration" (tek mediation entegrasyonuyla) erişilir. | **Kod** `SingleMediation` (oturum başına tek sağlayıcı; ikinci mediation SDK'sı başlatılamaz). **Doğrulayıcı** projede iki mediation SDK'sı varsa durdurur (`mediation.single`; durum rozeti Invalid der). Pakette tasarım gereği mediation'lar arası şelale yok. |
| Test ederken kendi reklamına tıklama, gösterim ve tıklamayı yapay şişirme; gösterim ve tıklamalar gerçek insan etkinliğinden gelmeli. | **Geliştirici**; **Kod** `UnregisteredDevice`, `TestModeRequired`. |
| "Minimize the number of active AppLovin accounts that you use." (Etkin AppLovin hesaplarını en aza indir.) | **Geliştirici**: tek hesap. |
| Reklamlar doğal olmayan dikkat çekmemeli, yanıltmamalı, geçersiz tıklamaya yol açacak yerlerde olmamalı; "not hidden or invisible, out of page, stacked, or stuffed" (gizli, görünmez, sayfa dışı, üst üste, tıkıştırılmış olmamalı). | **Kod** `NoStackedAds`, `NoAdViewInterference`; **Geliştirici** yerleşim. |
| AppLovin'in standart reklam şablonlarına ve reklamın çizimine müdahale yasak. | **Kod** `NoAdViewInterference`. |
| "Çocuk" sayılan kullanıcı için AppLovin SDK'sı başlatılamaz; yalnızca çocuklara yönelik uygulamalar kısıtlıdır. | **Doğrulayıcı** çocuklara yönelik `AdsSettings` ile MAX seçiliyse durdurur (`child.mediation`; MAX Google'ın Aileler listesinde de yok). |
| Test modu: `MaxSdk.SetTestDeviceAdvertisingIdentifiers(...)` SDK başlatılmadan önce; log satırı "Test Mode On: true"; test reklamlarında gösterim, tıklama ve gelir izlenmez. Örnek SDK anahtarı ya da test birimi yayımlanmaz; test reklamları hesabın kendi anahtarı ve birimleriyle verilir. | **Kod** `TestModeRequired`, `UnregisteredDevice`: Test sekmesinin listesinde olmayan cihazda development build SDK yerine simülatör sağlayıcıyı çalıştırır; listeyi başlatmadan önce SDK'ya vermek MAX sağlayıcısının işidir ve planlanmıştır (issue #86; henüz MAX sağlayıcısı yok). **Doğrulayıcı** cihaz listesi boşsa uyarır (`devices.empty`: her development build simülatör çalıştırır) ve Release sekmesini yansıtmayan Test sekmesini durdurur (`keys.test.mirror`); release yapılandırması hiçbir zaman cihaz taşımaz (`ProviderGate`, `TestModeRequired`). |
| Yaptırım: reklamların engellenmesi ya da kısıtlanması, hesap askısı, ödemelerin tutulması. | Yukarıdaki kuralların seçenek değil alt sınır olmasının nedeni. |

## Unity LevelPlay ve Unity Advertising

Okunan sayfalar: [Unity Advertising Politika Merkezi](https://unity.com/pages/unity-operate-policy-center),
[Yerleşim Politikası](https://unity.com/legal/placement-policy) (son güncelleme 2021-06-23),
[Geçersiz Etkinlik Politikası](https://unity.com/legal/invalid-activity-policy) (2021-06-23),
[Ödüllü Envanter Politikası](https://unity.com/legal/rewarded-inventory-policy) (2024-12-04),
[İçerik Politikası](https://unity.com/legal/content-policy) (2026-06-30),
[Unity Advertising Ek Koşulları](https://unity.com/legal/monetization-services-terms-of-service) (2026-06-30; "LevelPlay Mediation Platform" kapsamda),
[Unity paket entegrasyonu](https://docs.unity.com/grow/levelplay/sdk/unity/package-integration/),
[Entegrasyon testi](https://docs.unity.com/grow/levelplay/sdk/unity/integration-testing),
[Entegrasyon test paketi](https://docs.unity.com/grow/levelplay/sdk/unity/integration-test-suite),
[Unity Editor'de sahte reklam önizleme](https://docs.unity.com/grow/levelplay/sdk/unity/preview-mock-ads-in-editor).

| Kural (resmi ifade, kısaltılmış) | Paket |
|---|---|
| Yerleşimler düğmelerin yakınına ya da altına konamaz; kullanıcının rastgele dokunduğu alanlara konamaz; arka planda çalışamaz; uygulama açılmadan önce ya da kapandıktan sonra başlatılamaz; kullanıcı reklama tıklamadan ekrandan çıkabilmeli. | **Kod** `InterstitialNaturalBreakOnly`, `NoAdInBackground`, `NoAdViewInterference`; **Geliştirici** yerleşim. |
| Geçersiz etkinlik: yayıncı çalışanlarının sınırlı, olağan uygulama testi dışında reklama elle tıklaması; görüntüleme, tıklama, indirme ve yüklemeyi teşvik ya da ödüllendirme; botlar; cihaz kimliklerini değiştirme. | **Geliştirici**; **Kod** `UnregisteredDevice`, `TestModeRequired`. |
| Ödüllü: yalnızca kullanıcı her teklif için açıkça onay verdikten sonra; ödül ve gereken eylem açıkça belirtilir; kullanıcı reklamın kendisiyle etkileşime teşvik edilemez. | **Kod** `RewardedOnRequestOnly`; ödül yalnızca SDK'nın ödül callback'inde, tıklama için asla. |
| İçerik politikası: reklam ve uygulama hedef kullanıcının olgunluk düzeyine uygun olmalı; çocuklara yönelik bayrağı kimlik kullanımını belirler. | **Kod** `ChildSettingsForwarded`. |
| Ek Koşullar: her ihlal Unity'nin fesih ya da askıya alma hakkını doğurur; geçersiz etkinlik tutarları düşülür. | Yukarıdaki kuralların alt sınır olmasının nedeni. |
| Onay ve düzenleme ([Regulation advanced settings](https://docs.unity.com/grow/levelplay/sdk/unity/regulation-advanced-settings), 2026-10-24'te okundu): Google UMP ya da Google Additional Consent destekleyen bir CMP'den alınan GDPR onayı LevelPlay SDK'sıyla otomatik paylaşılır (SDK 7.7.0+); aksi halde `LevelPlayPrivacySettings.SetGDPRConsent(bool)` (9.5.0+); COPPA `LevelPlayPrivacySettings.SetCOPPA(true)` (9.4.0+) SDK başlatılmadan önce; CCPA `SetCCPA(true)`. Sayfa LevelPlay'in kendi onay formunu sunmaz. Aileler (2026-11-01'de okundu): çocuklara yönelik uygulama manifest'inden AD_ID iznini kaldırır ve init'ten önce `LevelPlay.SetMetaData("is_deviceid_optout","true")` çağırır; karma kitlede çocuk ya da yaşı bilinmeyen kullanıcılar için ayrıca yalnızca Aileler öz-sertifikalı SDK'larının başlamasına izin veren `SetMetaData("Google_Family_Self_Certified_SDKS","true")`. | **Kod** `ChildSettingsForwarded` (sağlayıcı çocuklara yönelik ve yaş altı bayraklarından `SetCOPPA` çağırır, Init'ten önce; çocuklara yönelik bayrakta `is_deviceid_optout` ve `Google_Family_Self_Certified_SDKS` de gönderir, #194; **Doğrulayıcı** `android.adid` manifest'ten AD_ID'nin kaldırılmasını ister); sağlayıcının onay akışı geçişlidir ve oyunun CMP'si için `SetGdprConsent` / `SetDoNotSell` sunar. **Kod** (#430) paylaşılan oyun çizimli akış `GameConsent.Register` (`Consent: GameFlow`) her oyuncuya bir kez, eşit ağırlıklı Kabul ve Reddet ile sorar, cevabı sürümle saklar, `LevelPlayProvider.ApplyConsent` ile Init'ten önce uygular; çocuklara yönelik veya yaş altı yapıda ekran göstermez, ret uygular, bunu her yapıda loglar ve analytics okuyucusunun analytics'i atmasını sağlar (#433); bölge algılamaz, çünkü UMP olmadan güvenilir bir AB/BK sinyali yoktur. |
| Test: test cihazları panelde reklam kimliğiyle eklenir ("Settings > Test devices"); test paketi başlatmadan önce `LevelPlay.SetMetaData("is_test_suite", "enable")`, başlattıktan sonra `LevelPlay.LaunchTestSuite()`, SDK 7.3.0+, yalnızca dikey. Demo ya da test App Key yayımlanmıyor; editör sahte modu `"editor"` anahtarı ve `"editor_banner"` gibi sahte birimlerle başlar ve "don't simulate network latency, failures, or reward logic" (ağ gecikmesini, hataları ve ödül mantığını taklit etmez). | **Kod** `TestModeRequired`, `UnregisteredDevice` (Test sekmesi Release anahtarını kopyalar; development build yalnızca listedeki cihazlarda canlı SDK reklamı ister, diğerlerinde simülatör sağlayıcı). Paketin kendi simülatörü editör sahtesinin kapsamadığı hata ve ödül senaryolarını kapsar. Debug paneli düğmesi test paketini açar. |

## Mediation içindeki ağlar

Bu SDK'lar mediation adapter'ı olarak kurulur, paket onları hiç çağırmaz. Politikaları yayıncıyı yine
de bağlar; satırlar her birinin yukarıdaki kuralların ötesinde ne eklediğini listeler.

| Ağ | Sayfa (2026-10-24'te okundu) | Ek kurallar | Paket |
|---|---|---|---|
| Meta Audience Network | [Audience Network Politikası](https://developers.facebook.com/docs/audience-network/optimization/best-practices/an-policy) | ads.txt ya da app-ads.txt tutan yayıncılar Audience Network'ü doğru listelemek zorunda; insanların kazara tıklayacağı yerlere reklam konamaz; reklam içeriği değiştirilemez, filtrelenemez, kesilemez; COPPA uyumu; ihlaller askı ya da fesih doğurur. | app-ads.txt üretici (**Doğrulayıcı** algılanan bir ağın app-ads.txt satırı yoksa uyarır, `appads.lines`); **Kod** `NoAdViewInterference`, `ChildSettingsForwarded`. |
| Pangle | [Tedarik Politikası](https://pangleglobal.com/knowledge/pangle-supply-policy) (Aralık 2025) | "Publishers should not click on their own ads"; geçiş reklamı kullanıcı etkileşimi sırasında aniden çıkamaz (yükleme ekranı, çıkış, oyun sırasında adlandırılmış); "must provide users with an option to skip the ad after 5 seconds" (5 saniye sonra atlama seçeneği); reklamlar alındığı gibi değiştirilmeden çizilir; ödüllü video otomatik gösterilemez ve tıklamayı ödüllendiremez; "primarily directed or marked at minors" (ağırlıkla reşit olmayanlara yönelik) uygulamalar desteklenmez; testler için ayrılmış test envanteri kullanılır. | **Kod** `InterstitialNaturalBreakOnly`, `InterstitialAfterTouch` (oyun dokunma beklemesi ayarladığında), `NoAdViewInterference`, `RewardedOnRequestOnly`; **Doğrulayıcı** çocuklara yönelik uygulamada Pangle için uyarır (`child.networks`); **SDK** atlama sayacı. |
| Chartboost (LoopMe) | [Koşullar](https://docs.chartboost.com/en/legal/terms-conditions/) (2025-11-19) | Sahte etkinlik "repeated manual clicks, click spam, robots" içerir; reklamın görünümü küçültülemez, engellenemez, içeriği değiştirilemez; 13 yaş altına yönelik oyun ve uygulama yasak; yeni hesaplar LoopMe onayına bağlı; askı, ödeme tutma, fesih. | **Kod** `NoAdViewInterference`; **Doğrulayıcı** çocuklara yönelik uygulamada Chartboost için uyarır (`child.networks`); **Geliştirici** tek hesap. |
| Mintegral | [Sahtekârlıkla mücadele](https://helpcenter.mintegral.com/en/docs/mtg-antifraud-measures) (2026 Ç1 güncellemesi); [Reklam kreatif politikaları](https://helpcenter.mintegral.com/en/docs/ad-policies) (2025-09-17, talep tarafı) | Bot trafiği, sahte sinyal üreten scriptler, uyuşmayan uygulama kimlikleri ve cihaz çiftlikleri engellenir; bunun ötesinde yayıncı yerleşim kuralı yayımlanmamış. Google'ın Aileler listesinde yok. | **Doğrulayıcı** çocuklara yönelik uygulamada Mintegral için uyarır (`child.networks`). |
| Liftoff Monetize (Vungle) | [Yayıncı yardım merkezi](https://support.vungle.com/hc/en-us/categories/360001994512-Publisher) | Hizmet Koşulları makalesi okunma tarihinde araçla açılamadı (HTTP 403); yardım merkezi "Accessing the Terms of Service (ToS)" makalesini listeliyor. Google'ın Aileler listesinde Vungle 6.10.4+ olarak var. | **Geliştirici**: kayıt sırasında koşulları oku ve tarihini buraya yaz. |
| DT Exchange (Digital Turbine) | [Yayıncı Hizmet Siparişi](https://www.digitalturbine.com/legal/service-order-for-publishers-fyber), [Tedarik Ortakları MSA](https://www.digitalturbine.com/legal/msa-supply-fyber) | DT'nin sahtekârlıktan kaynaklandığını belirlediği gelir düşülür; Hizmet Siparişi'nde yerleşim, çocuk ya da test modu kuralı yok. Google'ın Aileler listesinde DT Exchange SDK 8.2.1+ olarak var. | **Geliştirici**: kayıt sırasında MSA'yı oku. |
| InMobi | [Başlangıç](https://support.inmobi.com/monetize/getting-started), [COPPA](https://support.inmobi.com/monetize/privacy/coppa), [Yayıncı Politikası](https://advertising.inmobi.com/publisher-policy/) | İşaretlenen hesaplar "A temporary, reversible suspension pending investigation" (inceleme süresince geçici askı), doğrulanmış sahtekârlık "An irreversible block" (geri alınamaz engel); çocuklara yönelik uygulamalar panelde ve SDK'da `setIsAgeRestricted(true)` ile bildirilir; sandbox test cihazı reklam kimliğiyle kaydedilir. Yayıncı Politikası sayfasının gövdesi okunma tarihinde araçta kesildi; kayıt sırasında okuyun. | **Kod** `ChildSettingsForwarded` (mediation bayrağı iletir); **Geliştirici** politikayı oku. |

## PolicyGuard kural haritası

Brief'in istediği kurallar ve tanımsız yer kuralı, her biri yukarıdaki politikalara bağlı. Sayısal alt sınırlar bu belgede
değil koddadır; `Nexus.Ads.Core` içinde (issue #10) belirlenir ve test edilir, bir oyun tarafından
sıkılaştırılabilir, asla gevşetilemez.

| Kural kimliği | Korumanın engellediği | Politikalar |
|---|---|---|
| `RewardedOnRequestOnly` | Yapısal: tek gösterim yolu `AdController.Show(placement)` ve otomatik gösterim yok; başka formatla tanımlanmış yer `UnknownPlacement` olarak engellenir; gösterim başına bir makbuz: SDK'nın kazanıldı bildiriminde (öncesinde gelmediyse cevapta) yazılır ve `Rewarded` sonucuyla verilir; kapanıştan sonra tutulan ödül bekleyen ödüldür ve her derlemede `AdFailureLog`'a yazılır (`RewardRetainedDetail`). | AdMob ödül politikası; Unity Ödüllü Envanter Politikası; Pangle. |
| `InterstitialNaturalBreakOnly` | `NaturalBreak` işaretsiz yerde geçiş reklamı. Koruma yalnızca bu bayrağı okur: doğal araları oyun bildirir, uygulamadan çıkış ve oyun sırası algılanmaz, oturumun ilk saniyeleri `InterstitialFrequency` kapsamındadır. | AdMob izin verilmeyen uygulamalar; Play reklam politikası; Unity Yerleşim Politikası; Pangle. |
| `InterstitialFrequency` | En az aralığın içinde, oturumun ilk saniyelerinde, oyuncu cihazda `MinLifetimeSessionsBeforeInterstitial` kadar önceki oturuma ulaşmadan, oturum ya da gün üst sınırının üstünde ya da ödüllü reklamın hemen ardından geçiş reklamı; her formatta (ödüllü ve banner da), yerin kendi `FirstShowAfterSeconds` süresi dolmadan, bekleme süresi içinde ya da oturum veya gün üst sınırının üstünde gösterim. | AdMob "her iki kullanıcı eyleminde bir"; Play "tekrar tekrar". |
| `InterstitialAfterTouch` | Oyuncunun son dokunuşundan sonraki `NoInterstitialAfterTouchSeconds` içinde geçiş reklamı (0 = kapalı, varsayılan; basılı tutarak ya da sürükleyerek oynanan oyun ayarlar). Bootstrap'ın `UnityTouchInput`'u parmağı ya da sol fare tuşunu Input Manager'dan veya Input System 1.20.0 ve sonrasından kaydeder; oyuncuları başka girdiyle oynayan oyun `UnityTouchInput.Touched()` çağırır, hiçbir işaretçi okumayan bir build bekleme ayarlıyken bir kez uyarır. | Pangle "kullanıcı etkileşimi sırasında aniden"; Meta "kazara tıklanacak yer"; AdMob geçersiz trafik; Play dokunma ve kaydırmalar. |
| `NoStackedAds` | Tam ekran reklam açıkken ödüllü ya da geçiş reklamı gösterimi (banner yine gösterilebilir). Yükleme engellenmez: reklam gösterilirken denetleyici o formatı kapanana kadar yeniden yüklemez; diğer formatlar yüklenmeye devam eder. | AppLovin görünürlük kuralı; Play Aileler "birden çok reklam yeri". |
| `NoAdInBackground` | Uygulama görünür değilken gösterim. Uygulama gizliyken denetleyici yükleme de başlatmaz ve bekleyen yeniden denemeleri iptal eder; uygulama yeniden görünür olunca onları sürdürür (başlamış bir yükleme tamamlanır). | AdMob; Unity Yerleşim Politikası. |
| `NoRequestBeforeConsent` | Onay gereken yerde onay akışı bitmeden istek; gizlilik seçenekleri menüden erişilebilir kalır. | AdMob: `AdMobProvider`'ın her açılışta çalışan UMP akışı (#14); LevelPlay: `com.nexus.ads.admob` kuruluysa bootstrap'ın LevelPlay başlamadan önce çalıştırdığı aynı UMP akışı (`UmpConsentFlow`), LevelPlay bu onayı okur; ya da oyunun `AdsBootstrap.RegisterSharedConsentFlow` ile kaydettiği, cevabını `SetGdprConsent` ile ileten kendi `IConsentFlow`'u; hangisi olduğunu reklam ayarlarındaki `Consent`, tek bir platform için de o platformun `AndroidConsent` / `IosConsent` alanı söyler (#431) ve yalnızca o akış çalışır, söylediği akış kayıtlı değilken bootstrap hiç reklam başlatmaz (diğer kaynak için kayıtlı bir akış onun yerine geçmez) ve hiçbirini söylemeyen bir release build'i doğrulayıcı durdurur (`consent.form`, #63, #154, #181); hiç cevap vermeyen bir akış reklamları bekletir, çünkü geçen süre hiçbir zaman cevabın yerine geçmez; Google'ın akışı ise durum güncellemesi reklam isteğine izin verdiği anda cevap verir, böylece hiç dönmeyen bir form onay gerekmeyen yerde hiçbir şeyi bekletmez (#432); MAX onay sayfası sağlayıcısıyla birlikte okunur. |
| `ChildSettingsForwarded` | `AdsSettings`'teki çocuklara yönelik bayrağı, yaş altı bayrağı ve içerik derecesi olmadan başlatılan sağlayıcı. | AdMob Aileler; Play Aileler; AppLovin çocuk kuralı; Unity İçerik Politikası; InMobi COPPA. |
| `SingleMediation` | Aynı oturumda ikinci mediation sağlayıcısı. | AppLovin "tek mediation entegrasyonu". |
| `NoAutomaticRequests` | Önceden yükleme ya da yeniden deneme politikasından gelmeyen istek. Reklamsız hakkı geçiş reklamlarını kapsarken (`AdController.AdFreeCovers`, `Preload`'da denetlenir) geçiş reklamı yüklenmez; hak bitince yükleme başlar (harness AC76); ödüllü reklamlar muaftır, çünkü oyuncu onları kendisi ister (#494). | AdMob yenileme kuralı; AppLovin geçersiz istekler. |
| `NoAdViewInterference` | Paket bir SDK reklam görünümünü ya da kapatma düğmesini asla gizlemez, üstüne çizmez, boyutlandırmaz, değiştirmez. | Play 15 saniye kapatma kuralı; AppLovin, Pangle, Chartboost, Meta "alındığı gibi çizilir". |
| `TestModeRequired` | Sağlayıcının test modu ya da Google'ın örnek birimleri olmayan development build; bunlarla alınan release build. | AdMob test reklamları; MAX test modu; LevelPlay test cihazları. |
| `UnregisteredDevice` | Test sekmesinin cihaz listesinde olmayan bir cihazda development build'den canlı SDK isteği (yerine simülatör sağlayıcı çalışır). | Her platformun geçersiz trafik kuralları. |
| `UnknownPlacement` | Ayarlarda tanımlı olmayan ya da başka formatla tanımlanmış bir yer adı, her formatta. | Issue #8 karar 4; üretilen sabitleri bir yeri adlandırmanın tek yolu olarak tutar. |

## Paketin zorlayamadığı kurallar

Reklamlar bölümünün Kurulum sekmesi bunları kontrol listesi olarak gösterir; yayıncı her birini onaylar.

- Canlı reklama asla dokunma, kimseden de isteme. Yalnızca sağlayıcının test modu ya da örnek birimleriyle test et.
- Release build'i ya da canlı birimli herhangi bir build'i test edenlere, arkadaşlara ya da ekibe verme.
- Platform başına tek hesap; aynı şirket bilgileri ve Play Console e-postası.
- Mağaza kaydındaki geliştirici web sitesinde, etkin her ağı listeleyen `app-ads.txt` (dosyayı paket üretir; yayımlamak elle yapılır).
- Play Console: reklam beyanı, hedef kitle, Data safety, reklam kimliği beyanı; karma kitle için Aileler yaş ekranı.
- Reklam SDK'larını adlandıran bir gizlilik politikası URL'si (Türkiye için KVKK aydınlatma metni); ayar alanı boşsa doğrulayıcı uyarır.
- Trafik kaynakları: ağların geçersiz saydığı kaynaklardan satın alınmış yükleme yok.

## Test verisi ve SDK dağıtımı

Her sağlayıcının test için yayımladıkları ve Unity eklentisinin nasıl kurulduğu. Paketin
`versionDefines` girişleri bir sağlayıcıyı yalnızca SDK'nın UPM paketi asmdef'teki sürümde ya da daha yenisinde
varken derler (daha eskisinde doğrulayıcı `provider.compiled` ile başarısız olur); `.unitypackage`
içe aktarması paket adı taşımaz, o yüzden bu yolda doğrulayıcı uyarır ve elle konulacak scripting define'ı
adlandırır (`sdk.unitypackage`); UPM yolu tercih edilir.

| Sağlayıcı | Yayımlanmış test verisi | Test cihazları | Unity eklentisi |
|---|---|---|---|
| Google AdMob | Her format için örnek uygulama kimlikleri ve örnek reklam birimleri, Android ve iOS (`ca-app-pub-3940256099942544/...`), `PlatformCatalog.json` içinde. | `RequestConfiguration.TestDeviceIds` ya da AdMob arayüzü; emülatörler otomatik test cihazıdır. | OpenUPM `com.google.ads.mobile` (hızlı başlangıçta 11.6.0) ya da GitHub sürümlerinden `.unitypackage`. Ayar varlığı `Assets/GoogleMobileAds/Resources/GoogleMobileAdsSettings.asset`. |
| Unity LevelPlay | Yok. Editör sahte modu `"editor"` anahtarını kullanır; yalnızca yerleşimi kapsar. | Panel, Settings > Test devices, reklam kimliğiyle; ağ ataması "bir saat içinde sıfırlanır". | Unity kayıt defteri `com.unity.services.levelplay` (sayfada 9.5.1; GitHub deposunun son etiketi ve sürümü 2026-01-20 tarihli 9.3.0, yani kayıt defteri GitHub'ın önünde) ya da `UnityLevelPlay_v9.5.1.unitypackage`. Ad alanı `Unity.Services.LevelPlay`, `LevelPlay.Init(appKey)`. |
| AppLovin MAX | Yok. Test reklamları test modu açıkken hesabın SDK anahtarı ve birimleriyle gelir. | `MaxSdk.InitializeSdk()` öncesinde `MaxSdk.SetTestDeviceAdvertisingIdentifiers(string[])` ya da Mediation Debugger. | `https://unity.packages.applovin.com/` kapsamlı kayıt defteri, kapsamlar `com.applovin.mediation.ads`, `com.applovin.mediation.adapters`, `com.applovin.mediation.dsp` (eklentinin `AppLovinPluginMigrationHelper.cs` dosyasından, 2026-09-15 tarihli 8.6.6 sürümü), AppLovin'in yükleyici paketiyle kurulur; ya da `.unitypackage`. SDK anahtarı AppLovin > Integration Manager'da. |

### Kimlikler nerede durur

Gerçek reklam kimlikleri (AdMob uygulama ve birim kimlikleri, LevelPlay app key'leri, test cihaz kimlikleri) asla
commit'lenmez. Takip edilen `Assets/Resources/NexusAdsSettings.asset` bu alanları boş tutar; gerçek değerler Unity proje
kökündeki takip edilmeyen `NexusAdsIds.local.json` dosyasındadır (oyunun `.gitignore` dosyasına ekleyin). Dosya yoksa release
build başarısız olur (`AdsIdsOverlay.Apply(true)`); README'de "Ad ids stay out of git" bölümüne bakın.

## Kayıt linkleri

Hepsi okunma tarihinde yanıt verdi (aksi yazılmadıkça HTTP 200).

| Platform | Rol | Link | Not |
|---|---|---|---|
| Unity LevelPlay | mediation | https://cloud.unity.com | |
| AppLovin MAX | mediation | https://dash.applovin.com | onay süreci |
| Mintegral | ağ | https://dev.mintegral.com | |
| Liftoff Monetize | ağ | https://publisher.vungle.com | |
| Pangle | ağ | https://www.pangleglobal.com | |
| DT Exchange | ağ | https://console.fyber.com | |
| Meta Audience Network | ağ | https://business.facebook.com | |
| InMobi | ağ | https://publisher.inmobi.com | oturum olmadan 401 döner; giriş sayfası |
| Chartboost | ağ | https://dashboard.chartboost.com | |
| Google AdMob | ağ | https://admob.google.com | |

## App Tracking Transparency ve IDFA

#439 ile soruldu. Bu depo neyi yanıtlayabilir, neyi yanıtlayamaz (2026-11-23):

- **Deponun kendi kodu** IDFA'yı hiç okumaz: depodaki hiçbir dosyada `ATTrackingManager`, `ASIdentifierManager`,
  `requestTrackingAuthorization`, `NSUserTrackingUsageDescription` veya `AppTrackingTransparency` yoktur. Okunan tek
  cihaz kimliği `SystemInfo.deviceUniqueIdentifier`'dır (iOS'ta Unity'nin satıcı kimliği); yalnızca mediation seçili
  ve test modu açık bir geliştirme build'inde Test sekmesinin listesiyle karşılaştırmak için okunur. Paket onu hiçbir
  yere göndermez; kapı karşılaştırmıyorsa hiçbir şey okumaz (#133). Hata ayıklama panelindeki etiketi "vendor id,
  not the IDFA"dır.
- **ATT'yi kim ister: paket istemez. Bir mediation SDK'sının isteyip istemediği bu depodan belirlenemez.**
  LevelPlay, Google Mobile Ads ve ağ SDK'ları depoda tutulmaz (`com.nexus.ads.levelplay` ve `com.nexus.ads.admob`
  yalnızca onların genel API'sini çağırır; yerel iOS SDK'ları oyun projesi paketlerini çözünce gelir). Bir SDK'nın
  `requestTrackingAuthorization`'ı kendiliğinden çağırıp çağırmadığı ya da IDFA'yı yalnızca oyunun ATT izni varken
  okuyup okumadığı burada **doğrulanmadı**; tahmin etmeyin. Oyun bunu gönderdiği SDK sürümlerinden (satıcının iOS
  entegrasyon sayfası, her SDK'nın gizlilik manifesti, derlenmiş ikilide `ATTrackingManager` araması) doğrulayıp
  Apple'a öyle yanıt verir.
- **İstemi oyun yönetir.** Pakette ATT istemi yoktur. Kişiselleştirilmiş reklam için IDFA isteyen oyun ATT'yi kendisi
  çağırır, `NSUserTrackingUsageDescription` yazar, App Store Connect'in izleme sorusunu ve gizlilik etiketini
  SDK'ların yaptığıyla uyumlu yanıtlar. İzin yokken iOS sıfırlardan oluşan bir IDFA verir; bu kişiselleştirilmemiş
  yoldur.
- Doğrulanmadı: bir oyunun LevelPlay mediation'ındaki ağların ATT onaylıyken IDFA okuyup okumadığı ve her birinin
  gizlilik manifestinde ne beyan ettiği.

## App Review (Apple) notları

Kod adresleri yan tarafta verilmiş her ifade koddan okunmuştur; oyunun kendi eklediği şeyleri (ilerleme
kapıları, onay ekranı, IAP teklifi) oyun kendisi doğrular. İngilizce kanonik metin
[README'de](../README.md#app-review-notes) ve `com.nexus.firebase` README'sindedir; özet:

- Varsayılanlar (`AdPolicy.Default`): oturumun ilk 60 sn'sinde interstitial yok, iki interstitial arası 30 sn,
  ödüllü reklamdan sonra 30 sn, oturum ve gün sınırı yok, ilk interstitial ilk oturumdan itibaren
  (`MinLifetimeSessionsBeforeInterstitial` = 0), dokunuş sonrası bekleme kapalı. Çerçevede seviye ya da
  takvim tarihi kapısı yoktur; Notlarda böyle bir kapı varsa oyunun kodundaki yeri yazılmalıdır.
- Kill switch (`ads.kill_switch`) tüm reklam biçimlerini kapatır; uzaktan `ads.*` değerleri yalnızca
  tabanı sıkılaştırır (aralık ve gecikmeler büyür, sınırlar küçülür). Uzaktan yapılandırma reklam ekleyemez,
  tabanı gevşetemez, onayı kapatamaz. Çerçeve `FetchAsync` çağırmaz; oyun çağırmazsa hiçbir şey çekilmez.
- İnceleme build'i paketlenmiş varsayılanlara dayanmalıdır: `FirebaseAdsRemoteConfig` bağlanmaz ya da
  inceleme süresince `ads.*` anahtarları konsolda boş bırakılır.
- Onay zamanlaması: ayarlarda adı geçen onay akışı aracı SDK başlamadan önce çalışır ve bitene dek
  `NoRequestBeforeConsent` her gösterimi engeller. Reklam paketinde App Tracking Transparency istemi yoktur;
  ATT, `Info.plist` metni, gizlilik etiketi ve politikası oyunun işidir.
- Release build simülatörü hiç çalıştırmaz ve test yapılandırmasıyla SDK'ya bağlanmaz; simülatör editörde ve
  geliştirme build'inde listede olmayan cihazda çalışır. Listedeki cihaz, Test sekmesindeki anahtarlarla gerçek
  reklam isteyebilir; geliştirme build'i incelemeye gönderilmez.
- Notlar için kontrol listesi: doğrulayıcıyı Release sekmesinde çalıştır ve `[Nexus Ads] started` satırını oku;
  pacing sayılarını gönderilen ayar dosyasından kopyala; uygulanan seviye/tarih/oturum kapılarını yaz; ödüllü
  reklamın isteğe bağlı olduğunu ve ad-free yetkisinin kapsamını yaz; onay ekranını, ne zaman çıktığını ve
  nereden yeniden açıldığını yaz; IAP yolunu ve Restore'un yerini yaz (çekirdekte `IapService.RestorePurchases`
  vardır, düğmeyi oyun çizer); yapmadığın hiçbir şeyi yazma.
