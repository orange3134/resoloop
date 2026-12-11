These original images use two flat colors, RGB (216, 32, 24) above (8, 24, 216). Alpha variants use 255 above and 96 below. They are distributed under the project license.

The WebP, GIF, TIFF and AVIF samples were encoded with Pillow from this pattern. The animations and multi-page TIFF contain a second, vertically flipped copy. The RGB TIFF uses Adobe Deflate. The grayscale TIFF uses Pillow's L conversion. The 16-bit TIFF stores each 8-bit sample multiplied by 257. The PQ test changes the transfer characteristic in the alpha AVIF's nclx profile to 16 to exercise header inspection. The 10-bit SDR AVIF was encoded from the RGB pattern with libavif avifenc 1.3.0, using --depth 10 --yuv 444.

Most samples are 8×8. For grid.avif the same pattern was drawn at 128×64 and encoded with libavif avifenc 1.3.0 using --grid 2x1 --yuv 444. Clearing the hidden flag of each tile's ItemInfoEntry exposes both tiles alongside the primary image.
