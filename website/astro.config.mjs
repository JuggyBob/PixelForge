import { defineConfig } from 'astro/config';
import react from '@astrojs/react';
import tailwindcss from '@tailwindcss/vite';

export default defineConfig({
  site: 'https://juggybob.github.io',
  base: process.env.BASE_PATH || '/PixelForge',
  integrations: [react()],
  vite: { plugins: [tailwindcss()] },
});
