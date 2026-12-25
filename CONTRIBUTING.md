# Contributing

## Guidelines

- Değişiklikler mevcut kod stiline ve proje yapısına uyumlu olmalıdır.
- Gereksiz karmaşıklık oluşturan yapılar sadeleştirilmelidir.

## Dal ve pull request kuralları

Bu kurallar kod, test, yapılandırma ve dokümantasyon dahil tüm değişiklikler için geçerlidir.

1. Her yeni işten önce GitHub'daki `origin/master` ile yerel `master` dalının aynı commit'te olduğunu doğrula. Doğrulama yapılamıyorsa veya commit'ler farklıysa dal açmadan ve dosyaları değiştirmeden önce kullanıcıyı bilgilendir ve yönlendirmesini bekle.
2. Güncel `master` üzerinden işe özel bir dal aç. Aynı işin devamında o dalı kullan.
3. Commit ve push işlemlerini yalnızca çalışma dalında yap. Doğrudan `master` üzerinde çalışma, commit oluşturma veya `master` dalına push etme. “Commit ve push” talebi de çalışma dalı için geçerlidir.
4. Değişiklikleri `master` dalına almak için çalışma dalından `master` hedefli bir pull request (PR) aç. Birleştirmeyi yalnızca GitHub'daki PR üzerinden yap.
5. PR'ın `master` dalına birleştirildiğini GitHub'da doğrula. Yerel `master` dalına geç ve `git pull --ff-only origin master` ile güncelle.
6. Yalnızca PR'ın kaynak dalını hem GitHub'dan hem de yerelden sil. Her silme işleminden önce dalın son commit'inin PR'ın birleştirildiği andaki kaynak dal commit'iyle eşleştiğini doğrula. GitHub kaynak dalını otomatik olarak silmişse yerel temizliği tamamla. Birleştirilmemiş değişiklik varsa ilgili dalı koru ve kullanıcıya bildir.

## Coding Standards

### Comments Policy

- Gereksiz yorum satırları eklenmemeli ve mevcut gereksiz yorumlar kaldırılmalıdır.
- Kod kendi kendini açıklayabiliyorsa yorum yerine anlamlı isimlendirme tercih edilmelidir.
- Faydalı ve bakım değeri olan açıklamalar korunmalıdır.
- Aşağıdaki durumlarda yorum bırakılması önerilir:
  - Karmaşık iş kuralı açıklaması
  - Güvenlik açısından kritik kararların gerekçesi
  - Geçici workaround ve kaldırılma koşulu
  - Teknik borç veya bilinçli trade-off açıklaması
  - İlk bakışta anlaşılması zor, hata üretmeye açık akışlarda niyet açıklaması
- Eski davranışı veya bariz kod akışını tekrar eden yorumlardan kaçınılmalıdır.

## Pull Request Expectations

- Yapılan değişikliklerin kapsamı net olmalıdır.
- Gerekliyse test/manuel doğrulama adımları belirtilmelidir.
- İlgili yorum temizliği bu politika ile uyumlu olmalıdır.
