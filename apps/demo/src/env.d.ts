/// <reference types="vite/client" />

interface ImportMetaEnv {
  /** Optional gateway base URL. Defaults to the page's origin, which the dev and preview servers proxy. */
  readonly VITE_MOAV_BASE_URL?: string;
}

interface ImportMeta {
  readonly env: ImportMetaEnv;
}
