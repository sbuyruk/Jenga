import { leafletYukle } from './tasinmaz-harita.js';

export async function olustur(element, mevcutJson, yeniJson) {
    const L = await leafletYukle();
    if (!element.isConnected) throw new Error('Önizleme kapatıldı.');
    function sinirOlustur(json, style) {
        const geometri = JSON.parse(json);
        if (!['Polygon', 'MultiPolygon'].includes(geometri?.type)) throw new Error('Parsel geometrisi geçersiz.');
        const katman = L.geoJSON(geometri, { style, interactive: false });
        if (!katman.getBounds().isValid()) throw new Error('Sınır çizilemedi.');
        return katman;
    }
    const yeni = sinirOlustur(yeniJson, { color: '#00765c', weight: 4, fillOpacity: 0.16 });
    const mevcut = mevcutJson?.trim()
        ? sinirOlustur(mevcutJson, { color: '#793f91', weight: 3, dashArray: '8 6', fill: false })
        : null;
    const map = L.map(element);
    const observer = new ResizeObserver(() => map.invalidateSize());
    try {
        L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
            maxZoom: 19, attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
        }).addTo(map);
        const katmanlar = {};
        const alan = yeni.getBounds();
        yeni.addTo(map);
        if (mevcut) {
            mevcut.addTo(map);
            alan.extend(mevcut.getBounds());
            katmanlar['Mevcut sınır (kesikli)'] = mevcut;
        }
        katmanlar['Yeni sınır (düz)'] = yeni;
        L.control.layers({}, katmanlar, { collapsed: false }).addTo(map);
        map.fitBounds(alan, { padding: [24, 24], maxZoom: 19 });
        observer.observe(element);
        return { kapat() { observer.disconnect(); map.remove(); } };
    } catch (error) {
        observer.disconnect();
        map.remove();
        throw error;
    }
}
