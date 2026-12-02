# Nginx Runtime for JAG Probate

This directory contains the nginx runtime configuration for deploying the JAG Probate web application in production (OpenShift).

## Overview

The nginx runtime serves the built Vue.js application and proxies API requests to the backend service.

## Structure

```
nginx-runtime/
├── Dockerfile              # nginx base image with OpenShift S2I support
├── nginx.conf.template     # nginx configuration template
└── s2i/
    └── bin/
        ├── assemble        # S2I build script (minimal)
        ├── assemble-runtime # S2I runtime script (minimal)
        └── run             # Main entrypoint - configures and starts nginx
```

## Environment Variables

### Required
- `API_URL` - URL of the backend API (e.g., `http://api:5000/api/`)

### Optional
- `WEB_BASE_HREF` - Base path for the application (default: `/`)
- `HTTP_BASIC_USERNAME` - Username for HTTP Basic Auth
- `HTTP_BASIC_PASSWORD` - Password for HTTP Basic Auth
- `RealIpFrom` - IP range for real IP detection (default: `172.51.0.0/16`)
- `API_SERVICE_NAME` - OpenShift service name for API (e.g., `api`)
- `API_PATH` - API path prefix (default: `/api/`)
- `USE_SELF_SIGNED_SSL` - Enable self-signed SSL certificates
- `IncludeSiteminderHeaders` - Allow headers with underscores
- `CHEFS_BASE_URL` - CHEFS app base URL (e.g., `https://chefs-dev.apps.silver.devops.gov.bc.ca/app`); its origin is allowed in the report-only Content-Security-Policy

## Building the Image

```bash
cd docker
docker build -t jag-probate-web-runtime -f nginx-runtime/Dockerfile nginx-runtime/
```

## Running Locally

First, build your Vue application:

```bash
cd web
npm run build
```

Then run the nginx container:

```bash
docker run -p 8080:8080 \
  -v $(pwd)/web/dist:/tmp/app/dist:ro \
  -e API_URL=http://host.docker.internal:5000/api/ \
  jag-probate-web-runtime
```

Access the application at http://localhost:8080

## OpenShift Deployment

This image is designed to work with OpenShift's S2I build process:

1. Build the Vue application (`npm run build`)
2. Copy the `dist/` folder to `/tmp/app/dist` in the container
3. Set environment variables (API_URL, etc.)
4. nginx starts and serves the application

### Example OpenShift Configuration

```yaml
apiVersion: v1
kind: DeploymentConfig
metadata:
  name: probate-web
spec:
  template:
    spec:
      containers:
        - name: web
          image: jag-probate-web-runtime:latest
          ports:
            - containerPort: 8080
          env:
            - name: API_URL
              value: "http://api:5000/api/"
            - name: WEB_BASE_HREF
              value: "/probate/"
          volumeMounts:
            - name: app-dist
              mountPath: /tmp/app/dist
              readOnly: true
```

## Security

Both this runtime Dockerfile and the [release web Dockerfile](../web/Dockerfile.release)
pin the Debian-based NGINX 1.30.7 image by version and multi-platform image digest.
This release fixes [CVE-2026-123633 and related NGINX vulnerabilities](https://nginx.org/en/security_advisories.html).
Keep both image references aligned when updating NGINX.

Rebuild and deploy the web image to remediate existing containers; changing the
Dockerfiles alone does not patch running deployments. Verify the deployed image
with `nginx -v`. The generated application listeners do not enable HTTP/2, but
platform ingress and any deployed configuration overrides require a separate audit.

- Runs as non-root user (UID 104)
- Security headers configured (CSP, HSTS, X-Frame-Options, etc.) and sent on all responses, including errors
- A restrictive Content-Security-Policy is sent as `Content-Security-Policy-Report-Only`
  (violations are logged to the browser console, nothing is blocked). Once the form wizard,
  PDF previews and login/logout run without violations, promote it to `Content-Security-Policy`
  in `nginx.conf.template` and remove the permissive policy.
- Rate limiting enabled
- Optional HTTP Basic Authentication
- Server tokens disabled

## Logging

- Access logs: `/var/log/nginx/access.log`
- Error logs: `/var/log/nginx/error.log`
- Health check endpoint: `/nginx_status`

## Troubleshooting

### Check nginx configuration
```bash
docker exec <container> cat /etc/nginx/nginx.conf
```

### View nginx logs
```bash
docker logs <container>
```

### Test configuration
```bash
docker exec <container> nginx -t
```

## References

- [OpenShift nginx guide](https://torstenwalter.de/openshift/nginx/2017/08/04/nginx-on-openshift.html)
- Based on jasper project's nginx-runtime implementation
