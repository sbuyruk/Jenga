# Copilot Instructions

## Project Guidelines
- Kullanıcı önceki talebi tekrar açıklayıp 'baştan gözden geçir' dediğinde, önceki sonuçları varsaymak yerine özgün kapsamı ve mevcut workspace durumunu yeniden denetle; doğrulanmamış değişiklik iddialarından kaçın.
- Tüm değişikliklerde [dal ve pull request kurallarını](../CONTRIBUTING.md#dal-ve-pull-request-kuralları) uygula. Her yeni işten önce yerel `master` ile GitHub'daki `origin/master` eşleşmesini doğrula. Eşleşmiyorsa veya doğrulayamıyorsan kullanıcıyı bilgilendir ve yönlendirmesini bekle. Güncel `master` üzerinden ayrı dal aç, yalnızca çalışma dalına commit ve push yap. Değişiklikleri `master` dalına yalnızca GitHub'daki PR üzerinden birleştir.
- PR'ın birleştirildiğini doğruladıktan sonra yerel `master` dalına geç ve güncelle. Yalnızca ilgili çalışma dalını hem GitHub'dan hem de yerelden sil. Birleştirilmemiş değişiklik varsa dalı koru ve kullanıcıya bildir.
- Kullanıcı basitleştirme talep ettiğinde, kapsamı ve gereksiz varlıkları/dosyaları azaltmaya öncelik ver; karmaşıklığı artıran veya koruyan değişiklikleri, kapsam üzerinde açık bir anlaşma olmadan değiştirme.
