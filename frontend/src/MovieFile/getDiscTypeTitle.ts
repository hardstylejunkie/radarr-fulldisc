import translate from 'Utilities/String/translate';

export default function getDiscTypeTitle(
  discType: string | undefined
): string | null {
  switch (discType) {
    case 'blurayFolder':
      return translate('FullDiscBluray');
    case 'dvdFolder':
      return translate('FullDiscDvd');
    case 'iso':
      return translate('FullDiscIso');
    default:
      return null;
  }
}
