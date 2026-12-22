# Dependency patches

`npm ci` and `npm install` apply the `.patch` files in this folder through [patch-package](https://github.com/ds300/patch-package) (the `postinstall` script in `package.json`).

Every patch here is temporary. Remove it as soon as the package releases a real fix.

## cheerio-select+2.1.0.patch

**Why it exists:** `domutils` 4.0.2 and earlier have six denial-of-service advisories, and the fix was only released in 4.1.0. The `overrides` in `package.json` therefore force `domutils` 4 and `css-select` 7. `cheerio-select` 2.1.0 was written for `domutils` 3 and `css-select` 5 and uses functions that the newer versions removed. Without the patch, the docs build fails with `adapter.isTag is not a function`.

`cheerio-select` comes from `cheerio`, which the Docusaurus blog plugin and `@easyops-cn/docusaurus-search-local` use.

**When to remove it:** when a `cheerio-select` release supports `domutils` 4, or when `cheerio` no longer depends on `cheerio-select`. To check, run:

```bash
npm view cheerio-select version dependencies.domutils
npm view cheerio version dependencies
```

The patch can go once the first command shows `domutils` `^4.1.0` or later, or once `cheerio` no longer lists `cheerio-select`. The Docusaurus packages must also accept that `cheerio` version.

**How to remove it:**

1. Delete `cheerio-select+2.1.0.patch`.
2. Update the Docusaurus packages and `@easyops-cn/docusaurus-search-local`, so that they bring in the fixed `cheerio` and `cheerio-select`.
3. Keep the `css-select` and `domutils` overrides in `package.json` for as long as `npm audit` reports `domutils` without them. `renderkid` (from `html-webpack-plugin` and `pretty-error`) also asks for an old `domutils`, so they will probably outlive this patch. They work there without a patch.
4. If no other patches are left, also remove the `postinstall` script, the `patch-package` dev dependency, this folder and the `*.patch` rule in the root `.gitattributes`.
5. Run `npm install`, `npm audit` and `npm run build`. The audit must report no vulnerabilities, and the build must succeed.
