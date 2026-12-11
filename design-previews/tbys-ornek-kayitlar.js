// Örnek kayıtlar yerel olarak tutulur.
const records = [
 ['001','Mesken','Ankara','Çankaya','Ayrancı',218,7,128,'Kirada'],
 ['002','Dükkân','İstanbul','Kadıköy','Caferağa',316,12,86,'Kirada'],
 ['003','Arsa','İzmir','Urla','Kuşçular',142,8,1450,'Boş'],
 ['004','Tarla','Konya','Meram','Kaşınhanı',407,3,6700,'Kirada'],
 ['005','Mesken','Bursa','Nilüfer','İhsaniye',185,14,105,'Boş'],
 ['006','Dükkân','Ankara','Yenimahalle','Batıkent',321,5,160,'Kirada'],
 ['007','Mesken','İstanbul','Üsküdar','Selimiye',260,2,92,'Kirada'],
 ['008','Arsa','Bursa','Osmangazi','Demirtaş',501,6,815,'Boş'],
 ['009','Tarla','İzmir','Menemen','Emiralem',340,19,2800,'Boş'],
 ['010','Mesken','Konya','Selçuklu','Yazır',116,4,112,'Kirada']
].map(([id,type,city,district,quarter,block,parcel,area,rent]) => ({
 id:'TB-'+id,type,city,district,quarter,block,parcel,area,rent
}));
