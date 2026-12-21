# API local de crédito para vending con Qibixx

API .NET 8 para recibir una notificación de pago ya validada y abrir una sesión Cashless con el adaptador Qibixx MDB-USB. El componente Qibixx y su ejemplo independiente están en [send_credit_qibixx](https://github.com/atorment-oliver/send_credit_qibixx).

## Flujo

1. `POST /api/credits` valida autenticación, monto e identificador idempotente.
2. Registra la transacción como `PENDIENTE` antes de tocar el dispositivo.
3. En modo real, la instancia única del servicio mantiene COM abierto e inicializa el Cashless.
4. Cada pago cierra una sesión anterior inactiva y abre otra con el saldo pendiente más el importe nuevo. El saldo no consumido se conserva después de una venta; las solicitudes de producto se autorizan automáticamente dentro del saldo.
5. La API registra `OK` o `ERROR`. Una clave ya registrada no vuelve a enviar crédito; si quedó `PENDIENTE`, se debe comprobar la vending antes de tomar otra acción.

El `OK` significa que Qibixx confirmó el inicio de la sesión, no que el producto haya sido dispensado. Qibixx no expone una consulta independiente del saldo: el controlador mantiene el saldo pendiente mientras esta instancia de la API está activa. No reintentes una transacción con un identificador nuevo si la máquina ya muestra el crédito.

## Configuración

`appsettings.json` tiene la configuración del API y del Qibixx; ya no existe el nodo `Mdb`:

```json
{
  "LocalApi": {
    "ListenUrl": "http://127.0.0.1:5098",
    "Username": "<usuario existente>",
    "Password": "<contraseña existente>",
    "MaxCreditAmount": 500,
    "CreditLogPath": "C:\\Vending\\vending1.log"
  },
  "Qibixx": {
    "PortName": "COM3",
    "Address": "0x10",
    "SimulationMode": true
  }
}
```

- `Qibixx:PortName`: puerto asignado al adaptador Qibixx en el Administrador de dispositivos.
- `Qibixx:Address`: Cashless address confirmada para esta máquina (`0x10` o `0x60`). No elijas dirección al azar ni la compartas con otro periférico Cashless.
- `Qibixx:SimulationMode`: `true` prueba la API sin hardware; `false` abre el Qibixx, aplica configuración BOB y espera el estado `ENABLED` al iniciar.
- `LocalApi:Username` y `LocalApi:Password`: autenticación HTTP Basic.
- `LocalApi:ListenUrl`: dirección de escucha. `LocalApi:CreditLogPath`: log persistente. `LocalApi:MaxCreditAmount`: límite por llamada.

La instancia Qibixx se conecta al iniciar el API y mantiene el COM abierto. Cierra Qibixx Tool/Serial Tool y cualquier otro programa que haya abierto ese puerto. Para pruebas, conserva `SimulationMode: true`. Para operar, confirma previamente dirección, moneda, cableado y disponibilidad del canal Cashless en la vending; configura `false` solo entonces.

## Request

`POST /api/credits`, con HTTP Basic y `Idempotency-Key` estable por transacción:

```json
{
  "bank": "ALTOKE",
  "user": "JOHN",
  "amount": 1.00,
  "transactionId": "pago-2026-0001"
}
```

También se acepta `application` en lugar de `bank` por compatibilidad con el lector Android. El monto se envía una sola vez como valor decimal: `1.00` inicia una sesión por Bs 1. No es un contador de tramas.

Respuesta exitosa:

```json
{
  "transactionId": "pago-2026-0001",
  "status": "OK",
  "simulated": false,
  "duplicate": false,
  "amount": 1.0,
  "sessionStarted": true
}
```

Formato del log: `transactionId|fechaSolicitud|banca|usuario|monto|estado|fechaEstado|detalle`.

## Visual Studio y pruebas

Abre `ApiLocalCommand.sln` en Visual Studio 2022 con SDK .NET 8. Selecciona `Release` y `x64`, restaura paquetes y compila. El proyecto ya no requiere herramientas C++, la solución nativa `ComandosMDB` ni sus DLL.

El workflow ejecuta pruebas del controlador con un Qibixx simulado para verificar acumulación, cierre de la sesión anterior, conservación del saldo sobrante y cancelación de una solicitud VEND pendiente. También inicia la API en modo simulado y verifica `/health`, autenticación, validación de monto y deduplicación por `Idempotency-Key`. No sustituye la prueba física supervisada con la vending y el Qibixx.

El adaptador debe estar conectado como cashless slave al puerto `Peripheral` del Qibixx y el USB al PC. Usa la revisión de jumpers y el manual del Qibixx correspondiente a tu placa. No conectes simultáneamente otro maestro MDB ni envíes comandos desde dos programas al mismo COM.
