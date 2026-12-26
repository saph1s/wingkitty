/**
 * Initial OpenAPI contract stub matching WingKitty.Api (`/openapi/v1.json`).
 * Regenerate via `yarn api:generate` whenever Management API endpoints change.
 */
export interface paths {
  '/api/v1/system/info': {
    get: {
      responses: {
        200: {
          content: {
            'application/json': components['schemas']['SystemInfoResponse']
          }
        }
      }
    }
  }
}

export interface components {
  schemas: {
    SystemInfoResponse: {
      name: string
      version: string
      airGap: boolean
      storageProvider: string
      deliveryMode: string
      postQuantumSupported: boolean
      activeSigningAlgorithm: string
      hasExternalKek: boolean
      oidcEnabled: boolean
      supportedWinGetApiVersions: string[]
    }
  }
}
