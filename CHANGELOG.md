# Değişiklik Günlüğü

## v0.4.12

- CS2 SDR ping ölçümü (`Ölç ve otomatik sınırla`) artık CS2'nin açılışta otomatik yazdığı `[SteamNetSockets] Ping location:` satırlarını doğrudan okuyarak en yakın POP noktasını ve önerilen ping sınırını doğru belirler.
- Zorla RAM temizliği ve Windows Optimize içindeki standby RAM temizliği artık `SeProfileSingleProcessPrivilege` yetkisini etkinleştirerek `NTSTATUS 0xC0000061` hatasını çözer.
- Arayüz cilalandı: kart hover kenarlıkları, gradyan ana butonlar, çift tonlu arka plan ışığı, sol menüdeki `YENİ` güncelleme rozetinin kesilme hatası ve taşan durum metinleri (`TextWrapping`) düzeltildi.
- Kurulum paketi sıkıştırması `lzma2/fast` olarak güncellenerek uygulama içi güncelleme kurulum süresi belirgin şekilde hızlandırıldı.

## v0.4.11

- Güncelleme dosyaları artık tek tek karşılaştırılır; aynı olan çalışma zamanı dosyaları atlanır, kilitli dosyalar için güvenli yeniden deneme ve atomic/copy yedeği kullanılır.
- Güncelleme sırasında ilerleme penceresi gösterilir ve aynı klasördeki artık süreçler ile çift açılma çakışmaları engellenir.
- Taşınabilir güncelleme yarıda kalırsa değiştirilen dosyalar yedekten geri alınır; uygulama başarı veya hata sonucunu yeniden açıldığında gösterir.
- Eski sürümlerin ilk geçişte kilitli çalışma zamanı dosyalarına takılmaması için v0.4.11 GitHub yayını kurulum paketi üzerinden yapılır.

## v0.4.10

- Özel kartında kayıtlı ve etkin profil yoksa uyarı bildirimi yerine Uygulama Profilleri sayfası açılır.
- İlk kullanımda Özel türü seçilmiş, adı hazır ve uygulama yolu alanına odaklanmış profil oluşturucu gösterilir; kayıtlı fakat kullanılamayan özel profiller doğrudan düzenlemeye açılır.

## v0.4.9

- Ana Panel'de yalnızca CS ve Özel hazır mod kartları bırakıldı; Yayın, Tasarım ve İş kartları arayüzden kaldırıldı.
- CS modu yalnızca CS2/CS:GO süreçlerine geçici öncelik verir; OBS, ses ve anti-cheat süreçlerini korur ve durdurulunca ayarları geri yükler.
- Özel kısayol kayıtlı özel profili doğrudan başlatır; kayıtlı profil verileri korunur.
- Ana Panel'in dikey kaydırma ihtiyacı kaldırıldı; güç, telemetri ve hızlı işlem kartları tek ekrana sığacak şekilde sıkıştırıldı.

## v0.4.8

- CS2'nin kendi SDR POP ölçümü tek tıkla başlatılıyor; en düşük ölçülen değere 10 ms pay eklenerek eşleştirme sınırı öneriliyor.
- CS2 açıkken ayar dosyasına dokunulmuyor; ölçüm sonucu kalıcı kuyruğa alınıyor ve oyun kapandıktan sonra önceki değeri geri alma kaydıyla güncelleniyor.
- Otomatik ölçüm CS2 uygulama profillerine de kaydediliyor; profil başlatıcısı sonraki açılışta aynı sınırı uyguluyor.
- Modem/ağ geçidi ile genel internet RTT, oynama ve paket kaybı ayrı ölçülüyor; sonuçlar maç içi ping olarak sunulmuyor.

## v0.4.7

- Tek Tıkla Oyun Modu ve oyun profili kartları korunarak Yayın, Tasarım / Render, İş / Toplantı ve Özel kullanım kartları Ana Panel'e eklendi.
- Kullanım kartları ilgili türle yeni profil oluşturucuyu açıyor; kaydedilmiş genel profiller Ana Panel'den doğrudan başlatılabiliyor.

## v0.4.6

- Ana panelde kayıtlı oyun profilleri ayrı oyun kartları olarak gösteriliyor; var olan Tek Tıkla Oyun Modu korunuyor.
- NVIDIA ekran kartı sıcaklığı ondalıklı sürücü değerinden doğru okunuyor.
- CPU sıcaklığı, mevcutsa Windows sıcaklık probundan veya önceden kurulu donanım izleme sağlayıcısından okunuyor; sensör verisi yoksa durum açıkça belirtiliyor.

## v0.4.5

- CS2 için eşleştirme ping sınırı eklendi; seçilen değerin üzerindeki sunucu bölgeleri arama dışında bırakılabiliyor.
- Oyun profillerine CS2 ping sınırı ve seçilen arka plan uygulamalarının giden ağ trafiği için geçici Windows QoS sınırı eklendi.
- Oyun ve koruma listesi QoS sınırının dışında tutuluyor; profil kapanınca geçici ağ politikaları kaldırılıyor.
- Ağ paneli TCP ayarının UDP oyun ping'ini düşürmediğini ve DNS'in maç içi ping'i etkilemediğini açıkça belirtiyor.

## v0.4.4

- Uygulama profilleri Oyun, Yayın, Tasarım / Render, İş / Toplantı ve Özel kullanım türlerini destekliyor.
- Her profilde öncelik verilecek, korunacak ve isteğe bağlı olarak arka planda sınırlandırılacak işlemler seçilebiliyor.
- Yeni güvenli profil modu uygulamaları kapatmadan yalnızca işlem önceliklerini geçici olarak ayarlıyor; koruma listesi öncelik kurallarından üstün.
- Profil tetikleyicisi kapanınca özgün işlem öncelikleri geri yükleniyor; uygulama beklenmedik biçimde kapanırsa kayıtlı öncelikler sonraki açılışta kurtarılıyor.
- Yayın profilleri OBS ve ses/sohbet uygulamalarını koruyabiliyor; GPU ayarları kendiliğinden değiştirilmez.
- Eski oyun profilleri güç, DNS ve arka plan uygulaması ayarlarıyla çalışmaya devam ediyor.

## v0.4.3

- Uygulama güncellendikten sonra yeni sürümdeki değişiklikleri gösteren pencere eklendi.
- Değişiklik penceresi mevcut kurulumlarda yeni sürüm için bir kez açılır; ilk kurulumda gösterilmez.

## v0.4.2

- Windows mesaj kutuları W1SLEY temalı onay ve uyarı pencerelerine taşındı.
- Bildirim geçmişi, işlem toast'ları ve iptal isteği gönderebilen ilerleme pencereleri eklendi.
- Uygulama genelindeki renk, başlık, kart ve tablo düzeni yenilendi; Başlangıç sayfasına arama ve yönetilebilir girdiler filtresi eklendi.
- Çökme Dedektörü PowerShell çıktısı UTF-8 olarak okunuyor; uzun olay metinleri komşu sütunların üzerine taşmıyor.
- Sol menü ikonları yuvarlak zeminlerinde ortalandı.
- Sayfa geçişlerine, sol menüdeki seçili çizgiye ve canlı ölçüm değerlerine kısa, düşük maliyetli animasyonlar eklendi.
- Kritik sıcaklık uyarısı bir kez hafifçe vurgulanıyor; sürekli yanıp sönme kullanılmıyor.
- Bildirimlere isteğe bağlı, kısa çift tonlu bir ses eklendi. Ses Güncelleme Merkezi'ndeki tercihlerden kapatılabiliyor.
