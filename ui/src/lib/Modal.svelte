<script lang="ts">
  import { onMount, type Snippet } from 'svelte'
  let { title, error = '', onclose, children }: { title: string; error?: string; onclose: () => void; children: Snippet } = $props()
  let dialog: HTMLDialogElement
  onMount(() => {
    const previous = document.activeElement as HTMLElement | null
    dialog.showModal()
    return () => { dialog.close(); previous?.focus() }
  })
</script>

<dialog bind:this={dialog!} oncancel={(event) => { event.preventDefault(); onclose() }} aria-label={title}>
  <header class="modal-header"><h2>{title}</h2><button class="icon-button" aria-label="Close dialog" onclick={onclose}>✕</button></header>
  {#if error}<p class="notice error" role="alert">{error}</p>{/if}
  {@render children()}
</dialog>
