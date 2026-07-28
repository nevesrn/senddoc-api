(function () {
  const ACTION_HEADER = "Arquivo";
  const BUTTON_CLASS = "boleto-download-button";

  function isRelatorioBusca() {
    return window.location.pathname.indexOf("/relatorios") === 0;
  }

  function isNotificationOrComunicado(value) {
    return /^[NC]\d+/i.test(String(value || "").trim());
  }

  function getHeaderIndex(headers, pattern) {
    return headers.findIndex(function (th) {
      return pattern.test((th.textContent || "").trim());
    });
  }

  function onlyDigits(value) {
    return String(value || "").replace(/\D+/g, "");
  }

  function parseDateParts(value) {
    const text = String(value || "").trim();
    let match = /(\d{2})[\/.-](\d{2})[\/.-](\d{4})/.exec(text);
    if (match) return { day: match[1], month: match[2], year: match[3] };

    match = /(\d{4})[\/.-](\d{2})[\/.-](\d{2})/.exec(text);
    if (match) return { day: match[3], month: match[2], year: match[1] };

    const digits = onlyDigits(text);
    if (digits.length >= 8) {
      const first8 = digits.slice(0, 8);
      const yyyy = first8.slice(0, 4);
      const mm = first8.slice(4, 6);
      const dd = first8.slice(6, 8);
      if (+yyyy >= 2000 && +yyyy <= 2100 && +mm >= 1 && +mm <= 12 && +dd >= 1 && +dd <= 31) {
        return { day: dd, month: mm, year: yyyy };
      }

      const dmyDay = first8.slice(0, 2);
      const dmyMonth = first8.slice(2, 4);
      const dmyYear = first8.slice(4, 8);
      if (+dmyYear >= 2000 && +dmyYear <= 2100 && +dmyMonth >= 1 && +dmyMonth <= 12 && +dmyDay >= 1 && +dmyDay <= 31) {
        return { day: dmyDay, month: dmyMonth, year: dmyYear };
      }
    }

    return null;
  }

  function findRowDate(row, preferredIndex) {
    if (preferredIndex >= 0 && row.children[preferredIndex]) {
      const value = (row.children[preferredIndex].textContent || "").trim();
      if (parseDateParts(value)) return value;
    }

    for (let i = 0; i < row.children.length; i += 1) {
      const value = (row.children[i].textContent || "").trim();
      if (parseDateParts(value)) return value;
    }

    return "";
  }

  function buildBoletoJsonPath(xid, vencimento) {
    const id = onlyDigits(xid);
    const date = parseDateParts(vencimento);
    if (!id || !date) return "";

    const yyyyMMdd = date.year + date.month + date.day;
    const ddMMyyyy = date.day + date.month + date.year;
    return "FILA/S/" + yyyyMMdd + "/" + ddMMyyyy + id + ".json";
  }

  function getFileName(response) {
    const disposition = response.headers.get("content-disposition") || "";
    const utf8 = /filename\*=UTF-8''([^;]+)/i.exec(disposition);
    if (utf8) return decodeURIComponent(utf8[1].replace(/"/g, ""));

    const regular = /filename="?([^";]+)"?/i.exec(disposition);
    if (regular) return regular[1];

    return "boleto.pdf";
  }

  async function readError(response) {
    const text = await response.text().catch(function () { return ""; });
    if (!text) return "Falha ao gerar boleto.";

    try {
      const json = JSON.parse(text);
      const lines = [json.message || json.detail || text];
      const storage = json.storage || {};

      if (storage.blobAccountName) {
        lines.push("");
        lines.push("Conta do Blob: " + storage.blobAccountName);
      }

      if (storage.blobContainers && storage.blobContainers.length) {
        lines.push("");
        lines.push("Containers no Blob: " + storage.blobContainers.join(", "));
      }

      if (storage.publicBlobBaseUrls && storage.publicBlobBaseUrls.length) {
        lines.push("");
        lines.push("URLs base públicas:");
        storage.publicBlobBaseUrls.forEach(function (url) {
          lines.push("- " + url);
        });
      }

      if (json.directJsonPath) {
        lines.push("");
        lines.push("Caminho direto enviado:");
        lines.push("- " + json.directJsonPath);
      }

      if (json.blobFolders && json.blobFolders.length) {
        lines.push("");
        lines.push("Pastas tentadas no Blob:");
        json.blobFolders.slice(0, 12).forEach(function (path) {
          lines.push("- " + path);
        });
      }

      if (json.blobSearchFolders && json.blobSearchFolders.length) {
        lines.push("");
        lines.push("Pastas de busca por sufixo no Blob:");
        json.blobSearchFolders.slice(0, 12).forEach(function (path) {
          lines.push("- " + path);
        });
      }

      if (json.blobPaths && json.blobPaths.length) {
        lines.push("");
        lines.push("Arquivos tentados no Blob:");
        json.blobPaths.slice(0, 12).forEach(function (path) {
          lines.push("- " + path);
        });
      }

      return lines.join("\n");
    } catch (_) {
      return text;
    }
  }

  async function downloadBoleto(xid, vencimento, jsonPath, button) {
    const oldText = button.textContent;
    button.disabled = true;
    button.textContent = "...";

    try {
      const token = window.localStorage.getItem("token") || "";
      const params = new URLSearchParams({ xid: xid });
      if (vencimento) params.set("vencimento", vencimento);
      if (jsonPath) params.set("jsonPath", jsonPath);

      const response = await fetch("/api/obrigacoes/boleto?" + params.toString(), {
        method: "POST",
        headers: token ? { Authorization: "Bearer " + token } : {}
      });

      if (!response.ok) {
        throw new Error(await readError(response));
      }

      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      const link = document.createElement("a");
      link.href = url;
      link.download = getFileName(response);
      document.body.appendChild(link);
      link.click();
      link.remove();
      setTimeout(function () { URL.revokeObjectURL(url); }, 15000);
    } catch (error) {
      window.alert(error && error.message ? error.message : "Falha ao baixar boleto.");
    } finally {
      button.disabled = false;
      button.textContent = oldText;
    }
  }

  function enhanceTable(table) {
    const headRow = table.querySelector("thead tr");
    const body = table.querySelector("tbody");
    if (!headRow || !body) return;

    let headers = Array.from(headRow.children);
    let idIndex = getHeaderIndex(headers, /Obrig/i);
    if (idIndex < 0) return;

    let actionIndex = 0;
    if (!/^Arquivo$/i.test((headers[0].textContent || "").trim())) {
      const th = document.createElement("th");
      th.textContent = ACTION_HEADER;
      headRow.insertBefore(th, headRow.firstChild);
      idIndex += 1;
      headers = Array.from(headRow.children);
    } else {
      headers[0].textContent = ACTION_HEADER;
    }

    const vencimentoIndex = getHeaderIndex(headers, /Venc/i);

    Array.from(body.querySelectorAll("tr")).forEach(function (row) {
      if (row.children.length < idIndex + 1) return;
      if (row.querySelector("td[colspan]")) return;

      if (row.children.length < headers.length) {
        const td = document.createElement("td");
        row.insertBefore(td, row.firstChild);
      }

      const xid = (row.children[idIndex].textContent || "").trim();
      if (!xid || isNotificationOrComunicado(xid)) return;

      const cell = row.children[actionIndex];
      if (!cell || cell.querySelector("." + BUTTON_CLASS)) return;
      if (cell.querySelector("button")) return;

      const vencimento = findRowDate(row, vencimentoIndex);
      const jsonPath = buildBoletoJsonPath(xid, vencimento);

      const button = document.createElement("button");
      button.type = "button";
      button.className = "btn btn-blue btn-sm " + BUTTON_CLASS;
      button.textContent = "Ver boleto";
      button.addEventListener("click", function () {
        downloadBoleto(xid, vencimento, jsonPath, button);
      });
      cell.appendChild(button);
    });
  }

  function enhance() {
    if (!isRelatorioBusca()) return;

    Array.from(document.querySelectorAll("table.files-table")).forEach(function (table) {
      const text = (table.querySelector("thead") || table).textContent || "";
      if (/Obrig/i.test(text)) enhanceTable(table);
    });
  }

  let timer = 0;
  function scheduleEnhance() {
    clearTimeout(timer);
    timer = setTimeout(enhance, 80);
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", enhance);
  } else {
    enhance();
  }

  new MutationObserver(scheduleEnhance).observe(document.documentElement, {
    childList: true,
    subtree: true
  });

  window.addEventListener("popstate", scheduleEnhance);
  setInterval(enhance, 1500);
})();
