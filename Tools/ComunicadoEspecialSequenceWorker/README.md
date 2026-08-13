# ComunicadoEspecialSequenceWorker

Worker que avanca a cadencia de contato dos comunicados especiais importados pela web:

1. **Email1** (enviado no release)
2. Se **delivered** sem open/click apos `DeliveredWaitMinutes` -> **Email2**
3. Se **delivered** sem open/click -> **Email3**
4. Se **open** ou **click** em qualquer etapa -> **Completed** (sucesso)
5. Apos Email3 so delivered -> **WhatsAppPending** (WhatsApp fica fora do escopo)

## Deploy SRV-101

1. Executar scripts SQL (contact_sequence + tipoproduto).
2. Publicar:

```powershell
dotnet publish .\Tools\ComunicadoEspecialSequenceWorker\ComunicadoEspecialSequenceWorker.csproj -c Release -o .\publish-seq
robocopy .\publish-seq \\192.168.18.101\SendDocDeploy\ComunicadoEspecialSequenceWorker /MIR /XF appsettings.local.json
```

3. Criar/preservar `appsettings.local.json` (copiar `DefaultConnection` e Azure do ResendWorker/Api).
4. **No SRV-101**, como Administrador:

```powershell
powershell -ExecutionPolicy Bypass -File C:\SendDocDeploy\ComunicadoEspecialSequenceWorker\install-service.ps1
```

5. Conferir log:

```powershell
Get-Content C:\SendDocDeploy\ComunicadoEspecialSequenceWorker\service.out.log -Tail 20
```

Servico NSSM: `SendDocComunicadoEspecialSequenceWorker`

6. (Opcional) Republicar `SendDoc.Monitoring.Agent` com entrada `ComunicadoEspecialSequenceWorker` em `appsettings.srv101.json`.

## NSSM manual

```powershell
nssm install SendDocComunicadoEspecialSequenceWorker C:\SendDocDeploy\ComunicadoEspecialSequenceWorker\ComunicadoEspecialSequenceWorker.exe
nssm set SendDocComunicadoEspecialSequenceWorker AppDirectory C:\SendDocDeploy\ComunicadoEspecialSequenceWorker
nssm set SendDocComunicadoEspecialSequenceWorker AppStdout C:\SendDocDeploy\ComunicadoEspecialSequenceWorker\service.out.log
nssm set SendDocComunicadoEspecialSequenceWorker AppStderr C:\SendDocDeploy\ComunicadoEspecialSequenceWorker\service.err.log
nssm start SendDocComunicadoEspecialSequenceWorker
```

## Configuracao

| Chave | Descricao |
|-------|-----------|
| `ComunicadosEspeciaisSequence:PollMinutes` | Intervalo entre ciclos (padrao 15) |
| `ComunicadosEspeciaisSequence:DeliveredWaitMinutes` | Espera apos delivered antes do proximo e-mail (padrao 120) |
| `ComunicadosEspeciaisSequence:DryRun` | Apenas log, sem enviar |
| `ComunicadosEspeciaisSequence:EvolutionDailyMessageLimit` | Max mensagens Evolution/dia (Brasil UTC-3). Padrao **30**. `0` = sem limite. Conta consentimento + privacy/details/letter. Pos-ACEITO tem prioridade; cada carta reserva 3. |
| `ComunicadosEspeciaisSequence:EvolutionMaxSendsPerCycle` | Max envios por ciclo (padrao **2**) para espacar ao longo do dia |
| `ComunicadosEspeciaisSequence:EvolutionSendDelaySeconds` | Espera entre envios no mesmo ciclo (padrao **120**) |
| `ComunicadosEspeciaisSequence:WhatsAppPriorityLoteIds` | Lotes prioritarios no WA (ex.: `[250]`) |
