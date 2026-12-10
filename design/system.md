# Sistema existente · sincronización

Fuentes: `tailwind.config.js` (escala primary), `wwwroot/css/app.css` (botones y tema), `Views/Reportes/Index.cshtml` (panel, formularios y estados), `Views/Shared/_Layout.cshtml` (navegación).

## Colores

| Token | Valor | Uso y fuente |
|---|---|---|
| `primary-50` | `#eff6ff` | Fondo informativo · `tailwind.config.js` |
| `primary-100` | `#dbeafe` | Acento suave · `tailwind.config.js` |
| `primary-200` | `#bfdbfe` | Borde suave · `tailwind.config.js` |
| `primary-300` | `#93c5fd` | Acento · `tailwind.config.js` |
| `primary-400` | `#60a5fa` | Acento · `tailwind.config.js` |
| `primary-500` | `#3b82f6` | Foco · `tailwind.config.js` |
| `primary-600` | `#2563eb` | Acción y foco · `tailwind.config.js` |
| `primary-700` | `#1d4ed8` | Acción principal · `tailwind.config.js` |
| `primary-800` | `#1e40af` | Acción activa · `tailwind.config.js` |
| `primary-900` | `#1e3a8a` | Texto oscuro · `tailwind.config.js` |
| `primary-950` | `#172554` | Texto intenso · `tailwind.config.js` |
| `white` | `#ffffff` | Superficies y texto de botón · `Views/Reportes/Index.cshtml` |

## Tipografía

Pila sans del sistema de Tailwind; títulos `text-2xl font-bold`, subtítulos `text-lg font-semibold`, controles `text-sm` (`Views/Reportes/Index.cshtml`, `wwwroot/css/app.css`).

## Espaciado

Clases existentes `p-4`, `p-5`, `gap-4`, `gap-6`, `space-y-3` en `Views/Reportes/Index.cshtml`.

## Radios

`rounded-lg` en paneles, campos y botones (`Views/Reportes/Index.cshtml`, `wwwroot/css/app.css`).

## Sombras

`shadow-sm` en paneles secundarios (`Views/Reportes/Index.cshtml`).

## Movimiento

`transition-colors` en navegación (`Views/Shared/_Layout.cshtml`); sin duración ni curva propias declaradas en las fuentes leídas. Las propuestas no necesitan animación.

## Componentes

Botón primario azul, secundario blanco con borde, foco visible; campos con etiqueta, fecha desde/hasta y botón Actualizar; tarjetas claras con borde, listas y mensajes explicativos de datos ausentes. Navegación superior y lateral adaptable. Las vistas existentes contemplan tema oscuro; estas propuestas ilustran el claro. Fuentes: `wwwroot/css/app.css`, `Views/Reportes/Index.cshtml`, `Views/Shared/_Layout.cshtml`.
