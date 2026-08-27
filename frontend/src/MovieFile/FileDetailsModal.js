import PropTypes from 'prop-types';
import React from 'react';
import Label from 'Components/Label';
import Button from 'Components/Link/Button';
import Modal from 'Components/Modal/Modal';
import ModalBody from 'Components/Modal/ModalBody';
import ModalContent from 'Components/Modal/ModalContent';
import ModalFooter from 'Components/Modal/ModalFooter';
import ModalHeader from 'Components/Modal/ModalHeader';
import { kinds, sizes } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import MediaInfo from './Editor/MediaInfo';
import getDiscTypeTitle from './getDiscTypeTitle';

function FileDetailsModal(props) {
  const {
    isOpen,
    onModalClose,
    mediaInfo,
    discType
  } = props;

  const discTypeTitle = getDiscTypeTitle(discType);

  return (
    <Modal
      isOpen={isOpen}
      onModalClose={onModalClose}
      size={sizes.SMALL}
    >
      <ModalContent
        onModalClose={onModalClose}
      >
        <ModalHeader>
          {translate('Details')}
        </ModalHeader>

        <ModalBody>
          {
            discTypeTitle ?
              <Label kind={kinds.INFO}>
                {discTypeTitle}
              </Label> :
              null
          }

          <MediaInfo {...mediaInfo} />
        </ModalBody>

        <ModalFooter>
          <Button onPress={onModalClose}>
            {translate('Close')}
          </Button>
        </ModalFooter>
      </ModalContent>
    </Modal>
  );
}

FileDetailsModal.propTypes = {
  isOpen: PropTypes.bool.isRequired,
  onModalClose: PropTypes.func.isRequired,
  mediaInfo: PropTypes.object,
  discType: PropTypes.string
};

export default FileDetailsModal;
