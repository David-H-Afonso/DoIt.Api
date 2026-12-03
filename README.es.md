# DoIt API

[English](README.md) · [Español](README.es.md) · [Cliente web](https://github.com/David-H-Afonso/DoIt.Front) · [Actions](https://github.com/David-H-Afonso/DoIt.Api/actions) · [Versiones](https://github.com/David-H-Afonso/DoIt.Api/releases)

DoIt es un planificador autohospedado de tareas y rutinas. Su API gestiona tareas,
ocurrencias recurrentes, calendarios, asignaciones y notificaciones Web Push
opcionales. Usa ASP.NET Core, EF Core y SQLite.

## Ejecutar en local

Instala el [SDK de .NET 9](https://dotnet.microsoft.com/download/dotnet/9.0). Antes
de arrancar, define `JwtSettings__SecretKey` en el entorno del proceso con una
clave de firma aleatoria y única de al menos 32 caracteres. Guárdala fuera de Git.

```sh
git clone https://github.com/David-H-Afonso/DoIt.Api.git
cd DoIt.Api
mkdir -p .tmp
export DatabaseSettings__DatabasePath="$PWD/.tmp/doit.db"
dotnet restore DoIt.Api.sln
dotnet run --project DoIt.Api.csproj --launch-profile http
```

En PowerShell, usa `$env:NAME = 'valor'` para definir variables. El perfil HTTP
escucha en **http://localhost:5098**. `/api/health` indica el estado del servicio y
`/openapi/v1.json` muestra el esquema en desarrollo. SQLite se migra al arrancar.

## Configuración y Household

| Ajuste | Uso |
| --- | --- |
| `JwtSettings__SecretKey` | Clave de firma JWT compartida por las instancias de este despliegue. |
| `DatabaseSettings__DatabasePath` | Ruta SQLite con permiso de escritura. El contenedor usa `/app/data/doit.db` por defecto. |
| `CorsSettings__AllowedOrigins__0` | Origen exacto del navegador; añade entradas numeradas para otros frontends. |
| `HouseholdIntegration__RedirectUris` | URI de retorno de Household admitidas, exactas y separadas por comas. |
| `DOIT_WEBPUSH_ENABLED` | Activa Web Push. El envío también necesita `DOIT_WEBPUSH_PUBLIC_KEY`, `DOIT_WEBPUSH_PRIVATE_KEY` y `DOIT_WEBPUSH_SUBJECT`. |

El [contrato del proveedor](docs/household-provider-contract.md) explica el
consentimiento, los permisos de tareas y calendario, la renovación y la revocación.
Un permiso persistente puede recuperarse tras una caída sin pedir otro consentimiento
cuando la API actualizada de Household ya lo ha negociado.

## Compilar, probar y publicar

```sh
dotnet build DoIt.Api.sln --configuration Release
dotnet test DoIt.Api.sln --configuration Release --no-build
node scripts/versioning/cli.mjs install
```

Node.js 22+ solo es necesario para los [hooks de versionado por commit](scripts/versioning/README.md).
Las pruebas en `tests/DoIt.Api.Tests` usan SQLite desechable. Actions valida cada
commit, ejecuta las pruebas y publica el HEAD verificado de `master` como
`ghcr.io/david-h-afonso/doit.api:<versión>` y una release de GitHub. Los pushes a
`ci/*` construyen una imagen sin publicarla. El workflow no despliega a un servidor.

El contenedor escucha en el puerto **8080**. Conserva el volumen `/app/data` y
haz una copia de SQLite antes de actualizar. Si la API no arranca, comprueba la
clave de firma y los permisos de la base. Si el consentimiento de Household falla,
compara la URI de retorno con la lista exacta. Comunica errores reproducibles en
[GitHub Issues](https://github.com/David-H-Afonso/DoIt.Api/issues).
