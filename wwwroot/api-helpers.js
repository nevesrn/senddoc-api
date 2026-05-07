(function(){
  function toQuery(params){
    if(!params) return '';
    const usp = new URLSearchParams();
    Object.entries(params).forEach(([k,v])=>{ if(v!==undefined && v!==null && v!=='') usp.set(k, v); });
    const s = usp.toString();
    return s ? ('?' + s) : '';
  }

  function apiDownloadInsucesso(from, to, empresaId){
    const qs = toQuery({ from, to, empresaId });
    const url = '/api/relatorios/insucesso/export' + qs;
    // Tenta abrir direto (cookies ou auth por header serão tratadas pelo app, se aplicável)
    try { window.open(url, '_blank'); }
    catch { window.location.href = url; }
  }

  function apiDownload(){
    // Compatibilidade: se chamado sem args, baixa insucessos padrão
    if(arguments.length === 0){ return apiDownloadInsucesso(); }
    const a0 = arguments[0];
    if(typeof a0 === 'string'){
      const low = a0.toLowerCase();
      if(low.includes('insucesso')){
        return apiDownloadInsucesso(arguments[1], arguments[2], arguments[3]);
      }
      // Se for uma URL, dispara navegação
      if(a0.startsWith('/')){
        const params = (arguments[1] && typeof arguments[1] === 'object') ? arguments[1] : null;
        const url = a0 + toQuery(params);
        try { window.open(url, '_blank'); } catch { window.location.href = url; }
        return;
      }
    }
    // Fallback
    return apiDownloadInsucesso();
  }

  // Expõe globais esperados
  window.apiDownloadInsucesso = apiDownloadInsucesso;
  window.apiDownload = apiDownload;
})();

