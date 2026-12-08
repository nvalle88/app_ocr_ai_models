/* Cuándo APLICA una correlación (Lr46CorrelacionDXProcedimiento), según cada consumidor, leído de su configuración vigente
   (4-dic-2026). Una fila. Solo lectura.
     Corte            crédito de farmacia (api-prestador, regla CORRELACION_DIAGNOSTICO): aplica si está confirmada por una persona
                      O si su Probabilidad es MAYOR que este corte (69 → desde 70 %).
     ProcesosFarmacia los Proceso que acepta el crédito de farmacia (hoy «ProcesoAI»).
     ProcesosPortal   los Proceso que acepta la valorización de api-imed (autorizaciones del Portal de prestadores): ahí basta con
                      que la correlación esté activa. Si el parámetro no existe, api-imed usa «PortalAmbulatorio» (su valor por
                      defecto en el código). */
SELECT TOP 1
       Corte = c.Probabilidad,
       ProcesosFarmacia = LTRIM(RTRIM(ISNULL(c.Procesos, ''))),
       ProcesosPortal = ISNULL((SELECT TOP 1 LTRIM(RTRIM(p.Valor)) FROM Administracion.ParametroServicioWeb p WITH (NOLOCK)
                                WHERE p.Codigo = 'procesosCorrelacionPortal'), 'PortalAmbulatorio')
FROM CreditoFarmacia.CFConfiguracionCorrelacion c WITH (NOLOCK)
WHERE c.Estado = 1
ORDER BY c.Id DESC;
