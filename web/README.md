# Web Frontend

Vue 3 + TypeScript frontend for the Probate Management System.

## Technology Stack

- **Vue 3** - Progressive JavaScript framework
- **TypeScript** - Type-safe JavaScript
- **Vue Router** - Official router for Vue.js
- **Pinia** - State management
- **Axios** - HTTP client
- **bootstrap-v5-theme** - BC Gov CSS framework (https://bcgov.github.io/bootstrap-v5-theme/)
- **Vite** - Next generation frontend tooling

## Project Structure

```
web/
├── src/
│   ├── assets/          # Static assets (CSS, images)
│   ├── components/      # Reusable Vue components
│   ├── router/          # Vue Router configuration
│   ├── store/           # Pinia stores
│   ├── views/           # Page components
│   ├── App.vue          # Root component
│   └── main.ts          # Application entry point
├── index.html           # HTML template
├── package.json         # Dependencies
├── tsconfig.json        # TypeScript configuration
└── vite.config.js       # Vite configuration
```

## Development

### Local Development (Outside Docker)

```bash
cd web
npm install
npm run dev
```

The application will be available at http://localhost:8080

### Docker Development

From the `docker/` directory:

```bash
./manage build web
./manage start
```

Access at http://localhost:8080

## Available Scripts

- `npm run dev` - Start development server
- `npm run build` - Build for production
- `npm run serve` - Preview production build
- `npm run lint` - Lint and fix files
- `npm run test` - Run unit tests

### Wizard data hydration

When injecting saved or cross-step data into Form.io, use
`mergeIntoFormData` from `src/utils/formioMergeData.ts`. Child components
retain references to container data objects; replacing a container can leave
them reading defaults and autosaving blank answers on resume.

For browser regression checks, reopen Applicant and reload an organization
draft, then generate P1 and P5 through the UI. Verify the complete organization
address survives and P1 says "This applicant is not an individual." Cover
creditor, nominated, and court-appointed organizations, including an
international address, plus an individual draft as a control.

## API Integration

The frontend communicates with the backend API through Axios. API calls are proxied through Vite's dev server:

```javascript
// API requests go through proxy
axios.get('/api/health')  // → http://api:5000/api/health
```

### Proxy Configuration

See `vite.config.js` for proxy settings:

```javascript
proxy: {
  '^/api': {
    target: 'http://api:5000',
    changeOrigin: true,
  },
}
```

## Components

### App.vue

Root component with navigation bar and router view.

## State Management

Uses Pinia for state management. Stores will be added in `src/store/` as needed.

## Styling

- BC Gov Bootstrap v5 for component styling
- Custom CSS in `src/assets/main.css`
- Scoped styles in individual components

## Runtime Configuration

The frontend reads `/config.json` on startup and stores the values in Pinia before the app mounts.

This keeps deployment-specific settings out of the Vite build and allows OpenShift ConfigMaps or environment variables to update runtime behavior without rebuilding the image.

Current runtime config keys:

- `environment`
- `bceidRegisterUrl`
- `wizard.orchestration.mode`: `off` (default, existing behavior), `shadow` (log comparisons without changing behavior), or `active` (the Gate controls wizard navigation rules and derived fields).

The container startup scripts generate this file from runtime environment variables such as `APP_ENVIRONMENT` and `BCEID_REGISTER_URL`.

For Docker Compose, set `WIZARD_ORCHESTRATION_MODE` in `docker/.env` (see [the template](../docker/.env.template)) and recreate the web container. For standalone web images, set the same environment variable at container startup or use the `WIZARD_ORCHESTRATION_MODE` build argument to set the image's default. An unset or invalid mode falls back to `off`.

## Building for Production

```bash
npm run build
```

Dist files will be in `dist/` directory.

## Hot Module Replacement

HMR is enabled by default in development mode. Changes to Vue files will update instantly without full page reload, works with docker as well.

## TypeScript

The project uses TypeScript for type safety. Type definitions are in:

- `src/**/*.ts` - TypeScript files
- `src/**/*.vue` - Vue SFC with TypeScript in `<script setup lang="ts">`
- `tsconfig.json` - TypeScript configuration

## Browser Support

- Chrome
- Firefox
- Safari
- Edge
