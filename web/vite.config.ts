import { readFileSync } from 'node:fs'
import path from 'node:path'
import tailwindcss from '@tailwindcss/vite'
import { tanstackRouter } from '@tanstack/router-plugin/vite'
import react from '@vitejs/plugin-react'
import { defineConfig } from 'vite-plus'
import { reactDoctorRules } from './lint.rules'
import pkg from './package.json' with { type: 'json' }

// The one configuration file for the whole toolchain (ADR-0004): dev server and build, oxlint and
// oxfmt. `vp dev` serves the UI on 5173 and proxies /api to the server `dotnet run` starts; `vp
// build` writes into the server's wwwroot, so one `dotnet run` then serves the API and the UI
// together. The router plugin must come before the React plugin: it generates routeTree.gen.ts from
// src/routes, and React Fast Refresh has to see the generated file.
export default defineConfig({
  // The sidebar names the bundle the browser is running. Taken from package.json so there is one
  // place the number is written, and inlined so no request is spent on a constant.
  define: { APP_VERSION: JSON.stringify(pkg.version) },
  plugins: [
    tanstackRouter({ target: 'react', autoCodeSplitting: true }),
    // React Compiler through `oxc-transform-react`, the Rust port, rather than the Babel plugin:
    // Babel is the only thing this toolchain would otherwise have to install. The plugin calls its
    // native compiler support experimental, and a fatal diagnostic fails the transform loudly rather
    // than silently miscompiling, so the failure mode is a build error.
    react({ compiler: true }),
    tailwindcss(),
  ],
  resolve: {
    alias: { '@': path.resolve(import.meta.dirname, 'src') },
  },
  server: {
    port: 5173,
    // The dev server's own guard against DNS rebinding, the attack the server's Host check stops
    // (GHSA-qxhv-3r9w-q8h4): a page that rebinds its name to 127.0.0.1 could otherwise read the UI
    // and, through the proxy below, the API. Empty on purpose: Vite always answers `localhost`, names
    // under `.localhost` and IP addresses, and this adds no other name. Written out so the protection
    // is a decision here and not a default a Vite upgrade can change; `true` would switch it off.
    allowedHosts: [],
    proxy: {
      '/api': {
        target: 'http://localhost:5000',
        changeOrigin: true,
        // The server refuses a foreign Origin (GHSA-qxhv-3r9w-q8h4), so the dev server's own is
        // dropped and every other one passes through to be refused. See README.md.
        configure: (proxy) => {
          proxy.on('proxyReq', (proxyReq, req) => {
            if (req.headers.origin === 'http://localhost:5173') proxyReq.removeHeader('origin')
          })
        },
      },
    },
  },
  build: {
    outDir: '../CodeExplorer/wwwroot',
    emptyOutDir: true,
    // React gets a chunk of its own: about 218 kB that changes only when React is upgraded, so a
    // browser keeps it cached across releases of the app. Without a group, Rolldown merges every
    // chunk the first page needs into the entry, one ~600 kB file that a release re-downloads whole
    // and that trips Vite's 500 kB chunk warning. The startup total is the same either way.
    rolldownOptions: {
      output: {
        codeSplitting: {
          groups: [
            { name: 'react', test: /[\\/]node_modules[\\/](react|react-dom|scheduler)[\\/]/ },
          ],
        },
      },
    },
  },
  lint: {
    // routeTree.gen.ts is written by the router plugin on every run; linting it would only ever
    // report on generated code nobody edits.
    ignorePatterns: ['src/routeTree.gen.ts', 'dist'],
    // `vp check` is the gate (ADR-0004), and without these it never type-checks: a TypeScript error
    // passed it and was only caught by a separate `tsc -b`. Together they make the lint step run
    // tsgolint, which reports the compiler's errors and enables the type-aware rules.
    options: { typeAware: true, typeCheck: true },
    // `unicorn` and `oxc` are on by default and are named here because listing plugins replaces that
    // default. `react-perf` is deliberately absent: its rules forbid the inline handlers and object
    // props that React Compiler exists to memoize, so it would argue with the compiler.
    plugins: ['import', 'jsx-a11y', 'node', 'oxc', 'promise', 'react', 'typescript', 'unicorn'],
    // React Doctor's rules, for the security, correctness and accessibility checks the native
    // plugins have no equivalent of. See lint.rules.ts for which of its 906 rules are on and why.
    // @shadcn/lint holds the design-system rules: which Tailwind classes each shadcn component may
    // take. It finds the components and the theme through components.json. Registered only; no rule
    // of it is on yet.
    jsPlugins: [
      { name: 'react-doctor', specifier: 'oxlint-plugin-react-doctor' },
      { name: 'shadcn', specifier: '@shadcn/lint' },
    ],
    // Every category that finds real defects is an error. `pedantic` is off on purpose: on a React
    // codebase it is mostly max-lines-per-function and max-dependencies on components that are long
    // because JSX is long, and `style` overlaps with what oxfmt already decides.
    categories: { correctness: 'error', perf: 'error', suspicious: 'error' },
    rules: {
      ...reactDoctorRules,
      // The design system, checked. A page may place a shadcn component (layout classes are its own
      // business) but not re-dress it: its spacing, typography and shape belong to the component and
      // change there, as a variant, rather than drifting one call site at a time.
      //
      // Containers are the exception. A card, a table cell, a label or a breadcrumb has no look of
      // its own to protect beyond its frame: what it holds sets the type and the colour, as a muted
      // count in a cell or a mono path in a card does. The widgets (Button, Badge, Input, Select, …)
      // keep the strict default and change through a variant.
      'shadcn/no-restyle': [
        'error',
        {
          allow: ['layout'],
          contracts: [
            {
              pattern: '^(Card\\w*|Table\\w*|Label|Sidebar\\w*|Breadcrumb\\w*|ProgressValue)$',
              allow: ['layout', 'spacing', 'typography', 'color', 'motion'],
            },
          ],
        },
      ],
      // Colours and scale values come from the theme in styles.css, so a change to one reaches
      // every place that means the same thing.
      'shadcn/no-raw-colors': 'error',
      'shadcn/no-arbitrary-values': 'error',
      // Runtime values travel as CSS custom properties that a class reads, so every style is still
      // a class and the linter above can see it.
      'shadcn/no-inline-styles': 'error',
      'shadcn/require-static-classes': 'error',
      // A class Tailwind does not know generates no CSS and fails silently. This is how the missing
      // tw-animate-css was found.
      'shadcn/no-unknown-classes': 'error',
      // `jsx: 'react-jsx'` makes the compiler import the factory itself. The rule predates the
      // automatic runtime and would otherwise fire on every element in the app.
      'react/react-in-jsx-scope': 'off',
      'react-doctor/react-in-jsx-scope': 'off',
      // The Tailwind entry is imported for its side effect; that is how a Vite CSS entry is written.
      'import/no-unassigned-import': 'off',
      // Three of the type-aware rules `typeAware` (above) switches on, named so that they stay errors.
      // A CSS custom property in `style` needs no assertion, because src/cssProperties.d.ts declares
      // them. Tests are the one exception to the first, below.
      'typescript/no-unsafe-type-assertion': 'error',
      'typescript/no-unnecessary-type-assertion': 'error',
      'typescript/consistent-return': 'error',
    },
    // The one boundary the folder layout rests on, checked rather than remembered — the server has a
    // test for the same rule between its modules. `components/` is what every feature uses and
    // `lib/` is the HTTP client, the URL contracts and the query-key roots: a feature may reach into
    // either, and neither may reach back, or the shared half of the app depends on the half that is
    // allowed to change. The app frame lives in `src/app/` precisely because it does depend on
    // features, and is deliberately outside this list.
    overrides: [
      // components/ui is the shadcn source the components come from, where they are built out of
      // each other and out of arbitrary values the rules are right to refuse anywhere else. These
      // two rules police the call sites, not the design system's own definition.
      {
        files: ['src/components/ui/**'],
        rules: {
          'shadcn/no-restyle': 'off',
          'shadcn/no-arbitrary-values': 'off',
        },
      },
      // A component test calls the component as a plain function and reads the element tree it
      // returns, rather than rendering it into a DOM (see OverviewCard.test.tsx). React types an
      // element's props as `unknown`, so reading that tree is asserting its shape, and the test's
      // own expectations are what check the assertion: a wrong one fails the test, not a user.
      {
        files: ['src/**/*.test.ts', 'src/**/*.test.tsx'],
        rules: { 'typescript/no-unsafe-type-assertion': 'off' },
      },
      {
        files: ['src/components/**', 'src/lib/**'],
        rules: {
          'no-restricted-imports': [
            'error',
            {
              patterns: [
                {
                  group: ['@/features/*', '@/features/**'],
                  message:
                    'components/ and lib/ are shared by every feature and may not depend on one. Move what is shared into lib/ (a URL contract, the HTTP client) or components/, declare the fields a shared component renders as its own prop type rather than importing a feature response shape, or move the file into src/app/, which may depend on features.',
                },
              ],
            },
          ],
        },
      },
    ],
  },
  fmt: {
    // Excluded for the reason the lint list excludes it, and because the file itself asks to be:
    // the router plugin rewrites it on every run, so oxfmt and the generator disagree permanently —
    // `vp check` reported it unformatted and `vp check --fix` then rewrote it to the same bytes,
    // which is a gate no commit could ever pass.
    ignorePatterns: ['src/routeTree.gen.ts'],
    // The ending this checkout gave its files, read off this file's first line: `* text=auto` stores
    // LF and checks out CRLF on Windows and LF elsewhere. oxfmt has no `auto` and defaults to LF, so
    // a fixed value fails every file on the other platform.
    endOfLine:
      /\r?\n/.exec(readFileSync(import.meta.filename, 'utf8'))?.[0] === '\r\n' ? 'crlf' : 'lf',
    semi: false,
    singleQuote: true,
  },
})
