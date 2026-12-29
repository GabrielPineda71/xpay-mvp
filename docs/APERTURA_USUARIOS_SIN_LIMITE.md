# Apertura de usuarios sin límite de participantes

La apertura elimina el tope de participantes del alta administrativa, la
activación personal de Wallet y la habilitación de cartera. Cada recorrido
conserva sus requisitos y su solicitud expresa; activar una Wallet o habilitar
el producto no aprueba crédito ni crea una consulta al proveedor.

## Configuración

| Clave | Comportamiento |
|---|---|
| `XPAY_USUARIOS_SIN_LIMITE` | Sólo `true` exacto elimina el tope de participantes. Ausente, `false`, mayúsculas, espacios u otro valor conservan la modalidad limitada. Cerrado por defecto. |
| `XPAY_PILOTO_ALTA_HABILITADA` | Continúa siendo obligatorio `true` exacto para las tres incorporaciones. La apertura no sustituye este interruptor. |
| `XPAY_PILOTO_MAX_USUARIOS` | En modalidad limitada sigue siendo obligatorio un entero positivo; el máximo efectivo conserva el menor entre ese valor y 50. En apertura no se usa y no requiere sustituirse por un número artificial. |
| `MIDECISOR_PRODUCTION_ENABLED` | Continúa siendo obligatorio `true` exacto para habilitar nuevas solicitudes y para el proveedor productivo. |
| `XPAY_ALTA_WALLET_GUIADA_HABILITADA` | Sigue controlando la preparación/activación pública, con los documentos A/B1.3 exactos y su configuración vigente. |

`CapacidadUsuariosPiloto` concentra la política compartida. Una política ausente
significa incorporación deshabilitada; una política con `Limite=null` significa
apertura expresa. El autorregistro público sigue sujeto a su configuración,
modalidad `CUENTA_LIMITADA`, aceptaciones separadas y confirmación por correo;
la creación inicial de esa cuenta ya no tenía un tope de participantes.

## Controles conservados

- El alta administrativa sigue exigiendo SUPERUSUARIO activo, datos válidos y
  evidencia de consentimiento. No entrega una clave utilizable ni aprueba KYC.
- La Wallet personal sigue requiriendo correo confirmado, cuenta personal y
  contraseña vigentes, identidad actual VERIFF/approved, autorización biométrica
  vigente, documento consolidado y único, domicilio DANE, PIN6 activo y A/B1.3.
- Cartera conserva primer apellido compatible, Wallet activa y los requisitos
  personales actuales. La habilitación durable sigue siendo individual e
  idempotente; no se incorporan automáticamente cuentas existentes.
- Se conservan el interruptor financiero, KYC, autorización V1 de riesgo por
  solicitud propia, reglas de reconsulta y cupo existente, controles del
  proveedor, límites monetarios y controles de acceso a cada operación.
- Se mantienen transacciones, orden de AppLocks, auditorías y revocación de
  sesión de la activación. En apertura se omiten únicamente el conteo histórico
  para decidir capacidad y el rechazo por tope.

No se necesita una migración, backfill ni modificación de saldos. Se conservan
`wallet_preparaciones`, `cartera_piloto_habilitaciones`, sus índices únicos y la
historia de las tres fuentes de participantes. Los PDF y huellas v1.2 quedan
inalterados como evidencia histórica; los documentos v1.3 no fijan ese tope.

## Comprobación y reversión

Las pruebas unitarias cubren titulares sintéticos 51 y 200, flag ausente o
ambiguo, configuración limitada inválida, switches apagados y requisitos
personales incompletos. Los casos SQL de las tres vías verifican los mismos
titulares, una sola Wallet/habilitación por cuenta, evidencia e idempotencia,
saldo inicial cero y ausencia de crédito o aceptación V1 fabricados. El flujo
HTTP con transportes ficticios comprueba que la apertura sigue sin consultar
MiDecisor antes de la aceptación V1 y conserva el replay de una evaluación.

Las pruebas SQL sólo deben ejecutarse con una base sintética aislada de CI.
La implementación y sus pruebas no consultan configuración ni datos de
producción, no cambian ajustes del servicio ni publican un despliegue.

Retirar el flag o cambiarlo a `false` vuelve a aplicar el máximo histórico
configurado; si ya hay más participantes, se rechazan las nuevas incorporaciones
que no ocupaban plaza. No se borra ni libera capacidad automáticamente.
Las Wallet ya activadas conservan su prueba durable; las habilitaciones de
cartera ya contadas conservan su comportamiento de replay. La disponibilidad
sigue dependiendo de los demás requisitos e interruptores. Para pausar dinero
se conserva el interruptor financiero existente.
