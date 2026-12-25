# Jenga proje kuralları

Tüm değişikliklerde [CONTRIBUTING.md](CONTRIBUTING.md) dosyasındaki kuralları uygula.

- Her yeni işten önce yerel `master` ile GitHub'daki `origin/master` dalının aynı commit'te olduğunu doğrula. Eşleşmiyorsa veya doğrulayamıyorsan dal açmadan ve dosyaları değiştirmeden önce kullanıcıyı bilgilendir ve yönlendirmesini bekle.
- Güncel `master` üzerinden işe özel bir `codex/` dalı aç. Aynı işin devamında o dalı kullan.
- “Commit ve push” talebini yalnızca çalışma dalında uygula. Doğrudan `master` üzerinde çalışma, commit oluşturma veya `master` dalına push etme.
- Değişiklikleri `master` dalına yalnızca çalışma dalından açılan GitHub pull request'i (PR) üzerinden birleştir.
- PR'ın birleştirildiğini doğruladıktan sonra yerel `master` dalına geç ve güncelle. Yalnızca ilgili çalışma dalını hem GitHub'dan hem de yerelden sil. Birleştirilmemiş değişiklik varsa dalı koru ve kullanıcıya bildir.
