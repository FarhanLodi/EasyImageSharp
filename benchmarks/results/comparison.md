# Comparison with other libraries

Measured on 2026-12-22 with `benchmarks/EasyImageSharp.Comparison`: 6-core AMD Ryzen 5 4600H, Windows 11,
.NET 10.0.16. The image is a generated 3032×2008 photograph; the thumbnail row turns a 1920×1280 JPEG into a
400-pixel-wide one. [benchmarks/README.md](../README.md#comparison-with-other-libraries) has the commands and the
limits of these numbers.

## Speed, default threading

Median milliseconds, lower is better.

| Operation | EasyImageSharp 1.4.0 | ImageSharp 3.1.12 | SkiaSharp 4.159.0 | Magick.NET 15.1.2 |
|---|---:|---:|---:|---:|
| JPEG decode | 31.5 | 29.0 | 42.6 | 38.5 |
| PNG decode | 82.0 | 78.3 | 74.8 | 108.6 |
| WebP decode, lossless | 107.1 | 187.1 | 97.2 | 131.8 |
| Resize to half size | 7.4 | 26.5 | 52.1 | 117.3 |
| JPEG encode, quality 80 | 11.1 | 29.1 | 87.9 | 43.8 |
| PNG encode | 533.5 | 959.3 | 640.5 | 1484.9 |
| WebP encode, quality 80 | 113.8 | 1502.3 | 375.4 | 414.7 |
| JPEG to JPEG thumbnail | 16.8 | 18.9 | 24.0 | 40.9 |

## Speed, one core

| Operation | EasyImageSharp 1.4.0 | ImageSharp 3.1.12 | SkiaSharp 4.159.0 | Magick.NET 15.1.2 |
|---|---:|---:|---:|---:|
| JPEG decode | 36.3 | 28.7 | 43.8 | 44.7 |
| PNG decode | 82.0 | 78.1 | 75.7 | 111.4 |
| WebP decode, lossless | 106.5 | 194.4 | 102.3 | 134.4 |
| Resize to half size | 25.7 | 36.1 | 52.2 | 136.8 |
| JPEG encode, quality 80 | 27.3 | 30.1 | 88.8 | 51.8 |
| PNG encode | 541.2 | 998.7 | 648.8 | 1517.5 |
| WebP encode, quality 80 | 444.0 | 1569.4 | 379.8 | 419.7 |
| JPEG to JPEG thumbnail | 21.3 | 28.8 | 24.2 | 41.3 |

## Accuracy and file size

PSNR in dB, higher is better; `exact` means every pixel matches. In brackets, the largest error of a single channel.
The resize reference is computed in double precision, and the outermost four pixels are left out because the
libraries treat edges differently. SkiaSharp's resize uses a different filter.

| Check | EasyImageSharp | ImageSharp | SkiaSharp | Magick.NET |
|---|---:|---:|---:|---:|
| PNG decode vs original | exact | exact | exact | exact |
| WebP lossless decode vs original | exact | exact | exact | exact |
| JPEG decode vs original | 37.38 (42.0) | 37.33 (51.0) | 37.38 (42.0) | 37.38 (42.0) |
| Resize ×0.5 vs reference | exact | 101.66 (1.0) | 45.47 (28.0) | 56.46 (4.0) |
| Resize to 1000x663 vs reference | 99.57 (1.0) | 98.48 (1.0) | 43.66 (48.0) | 57.37 (2.0) |
| JPEG encode, quality 50 | 36.37, 102 KB | 36.37, 168 KB | 36.36, 103 KB | 36.36, 103 KB |
| JPEG encode, quality 80 | 37.06, 314 KB | 37.06, 391 KB | 37.04, 322 KB | 37.01, 323 KB |
| JPEG encode, quality 90 | 37.41, 681 KB | 37.41, 764 KB | 37.38, 697 KB | 37.31, 705 KB |
| WebP encode, quality 50 | 36.17, 31 KB | 36.45, 42 KB | 36.46, 41 KB | 36.46, 42 KB |
| WebP encode, quality 80 | 36.94, 76 KB | 36.93, 88 KB | 36.91, 89 KB | 36.92, 90 KB |
| PNG encode, size | 9,745 KB | 10,094 KB | 9,090 KB | 9,059 KB |
