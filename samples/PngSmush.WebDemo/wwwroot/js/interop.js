// PngSmush web demo — thin JS interop.
// Decoding is delegated to the browser (it speaks PNG/JPEG/WebP/... natively);
// everything past that — quantization + PNG encoding — is pure C# in WASM.
window.pngsmush = {
    // Decode image bytes to raw RGBA via a <canvas>.
    // Returns a Uint8Array laid out as: [width u32 LE][height u32 LE][R,G,B,A ...].
    async decode(bytes) {
        let bitmap;
        try {
            bitmap = await createImageBitmap(new Blob([bytes]));
        } catch (e) {
            throw new Error('Not a decodable image (unsupported format or corrupt file).');
        }
        const w = bitmap.width, h = bitmap.height;
        const canvas = document.createElement('canvas');
        canvas.width = w;
        canvas.height = h;
        const ctx = canvas.getContext('2d', { willReadFrequently: true });
        ctx.drawImage(bitmap, 0, 0);
        if (bitmap.close) bitmap.close();

        const rgba = ctx.getImageData(0, 0, w, h).data; // Uint8ClampedArray, length w*h*4
        const out = new Uint8Array(8 + rgba.length);
        const dv = new DataView(out.buffer);
        dv.setUint32(0, w, true);
        dv.setUint32(4, h, true);
        out.set(rgba, 8);
        return out;
    },

    // Wrap bytes in a Blob and return an object URL (for <img> previews).
    objectUrl(bytes, mime) {
        return URL.createObjectURL(new Blob([bytes], { type: mime || 'application/octet-stream' }));
    },

    revoke(url) {
        try { URL.revokeObjectURL(url); } catch { /* ignore */ }
    },

    // Trigger a browser download of the given bytes.
    download(name, bytes, mime) {
        const url = URL.createObjectURL(new Blob([bytes], { type: mime || 'application/octet-stream' }));
        const a = document.createElement('a');
        a.href = url;
        a.download = name;
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(() => URL.revokeObjectURL(url), 2000);
    }
};
