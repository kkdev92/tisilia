# Tisilia-chan brand assets

The [version 2.0.0 inventory](./manifest.json) lists all 21 JPEGs, their dimensions, SHA-256 digests, background colors and alternative text.

## Where the artwork appears

| Use | Image |
| --- | --- |
| Repository README | [Light banner](./banners/readme-banner-light.jpg) |
| NuGet packages | [128 px icon](./icons/nuget-icon.jpg) |
| Explorer empty state | [Light](./illustrations/mascot-chibi-light.jpg) and [dark](./illustrations/mascot-chibi-dark.jpg) illustrations, displayed at 144 px |

Explorer bundles its own copies of the two 512 px illustrations and the [brand policy](./BRAND-ASSET-POLICY.md). After changing any of those files here, run `npm run brand:sync` from the repository root. Run `npm run brand:check` to verify the copies and the NuGet icon without writing files.

## Placement

Use each JPEG at its original aspect ratio. The illustrations have opaque ivory (`#FFF9E9`) or dark charcoal (`#1B1C27`) backgrounds. Choose the matching image for the current theme. In a package README, use the compact banner or the 176 × 220 illustration. Keep installation instructions and other essential information in surrounding text.

Tisilia-chan wears a gold pin with a white star on her left braid. The blue and purple link clasp sits on her chest bow. Preserve the side of the braid and the orientation of the clasp. The standalone link mark has a blue ring on the left, a purple ring on the right and a horizontal gold bar.

## Files

| File, relative to this folder | Pixels | Bytes | Intended use |
| --- | --- | ---: | --- |
| `icons/nuget-icon.jpg` | 128 x 128 | 11,949 | Embedded icon shared by all Tisilia NuGet packages |
| `icons/avatar-256.jpg` | 256 x 256 | 37,741 | Compact avatar or documentation portrait |
| `icons/avatar-512.jpg` | 512 x 512 | 116,167 | GitHub or social profile avatar |
| `icons/avatar-1024.jpg` | 1024 x 1024 | 331,673 | High-resolution avatar for future non-upscaled exports |
| `icons/link-mark-light.jpg` | 256 x 256 | 12,905 | Supporting connection mark; not a replacement for the mascot icon |
| `icons/link-mark-dark.jpg` | 256 x 256 | 11,918 | Supporting connection mark; not a replacement for the mascot icon |
| `banners/readme-banner-light.jpg` | 1600 x 480 | 166,377 | Root GitHub README hero; display at up to 100% width |
| `banners/readme-banner-dark.jpg` | 1600 x 480 | 178,482 | Root GitHub README hero; display at up to 100% width |
| `banners/package-banner.jpg` | 960 x 240 | 62,472 | Compact NuGet and npm README header, after public URL verification |
| `social/github-social-preview.jpg` | 1280 x 640 | 194,320 | GitHub Settings > Social preview upload |
| `social/social-card.jpg` | 1200 x 630 | 185,815 | Website Open Graph image or general link card |
| `social/release-card.jpg` | 1600 x 900 | 260,359 | Release announcement artwork with a full-body mascot |
| `illustrations/mascot-full-light.jpg` | 1024 x 1536 | 247,500 | Full-body illustration for the product site, docs or release compositions |
| `illustrations/mascot-docs-light.jpg` | 640 x 800 | 136,987 | Documentation guide illustration; use at 220-320 CSS px width |
| `illustrations/mascot-chibi-light.jpg` | 512 x 512 | 83,712 | Explorer welcome or empty-state illustration |
| `illustrations/mascot-chibi-small-light.jpg` | 160 x 160 | 12,457 | Small UI decoration, no text or status meaning |
| `illustrations/mascot-full-dark.jpg` | 1024 x 1536 | 250,867 | Full-body illustration for the product site, docs or release compositions |
| `illustrations/mascot-docs-dark.jpg` | 640 x 800 | 138,402 | Documentation guide illustration; use at 220-320 CSS px width |
| `illustrations/mascot-chibi-dark.jpg` | 512 x 512 | 83,601 | Explorer welcome or empty-state illustration |
| `illustrations/mascot-chibi-small-dark.jpg` | 160 x 160 | 13,368 | Small UI decoration, no text or status meaning |
| `illustrations/mascot-docs-small.jpg` | 176 x 220 | 18,762 | Optional small standalone illustration for a package README instead of its banner |

The [manifest](./manifest.json) lists the source artwork, colors and exact file digests.

## Artwork and usage

The documentation illustrations and social card show Tisilia-chan holding a glowing card. The README banners, GitHub preview image and release card use her welcoming pose. The package banner and full-length illustrations use the front pose. Explorer uses the waving chibi pose.

Some artwork was created with generative AI and then edited for Tisilia. Lettering uses Segoe UI. This directory contains the finished JPEGs, inventory and documentation. No fonts or original transparent images are bundled.

The MIT license covers the Tisilia source code. See the [brand policy](./BRAND-ASSET-POLICY.md) for use of Tisilia names, logos, Tisilia-chan artwork and other brand assets. See [NOTICE](../../../NOTICE) for third-party notices.
